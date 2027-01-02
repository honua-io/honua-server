// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Import.RasterImport;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public class RasterImportEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/raster/formats")]
    public async Task GetRasterFormats_ReturnsAllSupportedExtensions()
    {
        // Act
        var response = await _client.GetAsync("/api/v1/admin/import/raster/formats");

        // Assert
        response.BeSuccessful();
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain(".tif");
        content.Should().Contain(".tiff");
        content.Should().Contain(".png");
        content.Should().Contain(".jpg");
        content.Should().Contain("GeoTIFF");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithEmptyFile_Returns400()
    {
        // Arrange
        using var content = new MultipartFormDataContent();
        var emptyFile = new ByteArrayContent(Array.Empty<byte>());
        emptyFile.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "empty.tif"
        };
        content.Add(emptyFile);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithMissingLayerId_Returns400()
    {
        // Arrange
        using var content = new MultipartFormDataContent();
        var fileBytes = CreateMinimalGeoTiffBytes();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("test-raster"), "name");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("layerId");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithMissingName_Returns400()
    {
        // Arrange
        using var content = new MultipartFormDataContent();
        var fileBytes = CreateMinimalGeoTiffBytes();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("name");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithUnsupportedFormat_Returns400()
    {
        // Arrange
        using var content = new MultipartFormDataContent();
        var fileBytes = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.bmp"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Unsupported raster format");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "MultipartFormDataContent owns and disposes its parts.")]
    public async Task ImportRaster_WithInvalidTiffHeader_Returns415NamingTheFormat()
    {
        // Arrange: file with .tif extension but invalid header
        using var content = new MultipartFormDataContent();
        var fileBytes = new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "invalid.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("invalid.tif").And.Contain("is not a TIFF file");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "MultipartFormDataContent owns and disposes its parts.")]
    public async Task ImportRaster_AbovePixelCeiling_Returns413NamingTheLimit()
    {
        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(CreateTiffHeaderDeclaring(width: 8192, height: 8192));
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "large.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("large-raster"), "name");

        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("8192 x 8192 pixels").And.Contain("cloud raster");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithNoFile_Returns400()
    {
        // Arrange: multipart with only form fields, no file
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Raster file is required");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_PngWithoutWorldFile_Returns400()
    {
        // Arrange: PNG without world file (no SRID either)
        using var content = new MultipartFormDataContent();
        var pngBytes = CreateMinimalPngBytes();
        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.png"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("require a world file");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_PngWithSridButNoWorldFile_Returns400()
    {
        // Arrange: PNG with explicit SRID but no world file — SRID alone cannot
        // replace the geotransform, so import must be rejected
        using var content = new MultipartFormDataContent();
        var pngBytes = CreateMinimalPngBytes();
        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.png"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");
        content.Add(new StringContent("4326"), "srid");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("require a world file");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithInvalidTileZoomLevels_Returns400()
    {
        // Arrange
        using var content = new MultipartFormDataContent();
        var fileBytes = CreateMinimalGeoTiffBytes();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");
        content.Add(new StringContent("abc,xyz"), "tileZoomLevels");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("tileZoomLevels");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithOutOfRangeTileZoomLevels_Returns400()
    {
        // Arrange: valid integers but outside 0-24 range
        using var content = new MultipartFormDataContent();
        var fileBytes = CreateMinimalGeoTiffBytes();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");
        content.Add(new StringContent("0,5,25"), "tileZoomLevels");

        // Act
        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("tileZoomLevels");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithInvalidAcquisitionDate_Returns400()
    {
        using var content = new MultipartFormDataContent();
        var fileBytes = CreateMinimalGeoTiffBytes();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-raster"), "name");
        content.Add(new StringContent("definitely-not-a-timestamp"), "acquisitionDate");

        using var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("acquisitionDate");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WithValidAcquisitionDate_PassesTimestampToImportService()
    {
        var expectedAcquisitionDate = DateTimeOffset.Parse("2024-02-15T00:00:00Z", CultureInfo.InvariantCulture);
        RasterImportRequest? capturedRequest = null;

        var rasterImportService = Substitute.For<IRasterImportService>();
        rasterImportService.DetectFormat("test.tif").Returns(SupportedRasterFormat.GeoTiff);
        rasterImportService.ImportAsync(Arg.Any<RasterImportRequest>(), Arg.Any<IProgress<RasterImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedRequest = callInfo.Arg<RasterImportRequest>();
                return Task.FromResult(RasterImportResult.CreateSuccess(
                    rasterId: 42,
                    layerId: 1,
                    name: "test-raster",
                    format: SupportedRasterFormat.GeoTiff,
                    srid: 4326,
                    width: 1,
                    height: 1,
                    bandCount: 1,
                    statisticsBands: 1,
                    tilesGenerated: 0,
                    duration: TimeSpan.Zero));
            });

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRasterImportService>();
                services.AddSingleton(rasterImportService);
            });

        await fixture.InitializeAsync();
        try
        {
            using var content = new MultipartFormDataContent();
            var fileBytes = CreateMinimalGeoTiffBytes();
            var fileContent = new ByteArrayContent(fileBytes);
            fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
            {
                Name = "file",
                FileName = "test.tif"
            };
            content.Add(fileContent);
            content.Add(new StringContent("1"), "layerId");
            content.Add(new StringContent("test-raster"), "name");
            content.Add(new StringContent(expectedAcquisitionDate.ToString("O")), "acquisitionDate");

            using var response = await fixture.Client.PostAsync("/api/v1/admin/import/raster", content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            capturedRequest.Should().NotBeNull();
            capturedRequest!.AcquisitionDate.Should().Be(expectedAcquisitionDate);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WhenImportServiceThrows_ReturnsSanitizedError()
    {
        var rasterImportService = CreateGeoTiffImportServiceThrowing(new InvalidDataException("sensitive raster parser detail"));

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRasterImportService>();
                services.AddSingleton(rasterImportService);
            });

        await fixture.InitializeAsync();
        try
        {
            using var content = new MultipartFormDataContent();
            var fileBytes = CreateMinimalGeoTiffBytes();
            var fileContent = new ByteArrayContent(fileBytes);
            fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
            {
                Name = "file",
                FileName = "test.tif"
            };
            content.Add(fileContent);
            content.Add(new StringContent("1"), "layerId");
            content.Add(new StringContent("test-raster"), "name");

            using var response = await fixture.Client.PostAsync("/api/v1/admin/import/raster", content);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().Contain("Raster import request is invalid.");
            body.Should().NotContain("sensitive raster parser detail");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WhenPostgisRasterMissing_Returns503WithOperatorAction()
    {
        var body = await PostGeoTiffExpecting503Async(new RasterStorageUnavailableException());

        body.Should().Contain("postgis_raster");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WhenGdalDriversDisabled_Returns503NamingTheDrivers()
    {
        var body = await PostGeoTiffExpecting503Async(
            RasterStorageUnavailableException.ForDisabledGdalDrivers(["GTiff", "PNG"]));

        body.Should().Contain("GTiff, PNG");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportRaster_WhenLayerBusy_Returns409WithRetryAfter()
    {
        const string BusyDetail = "Another raster import into layer 1 is still running. Retry after it completes.";
        var rasterImportService = Substitute.For<IRasterImportService>();
        rasterImportService.DetectFormat("test.tif").Returns(SupportedRasterFormat.GeoTiff);
        rasterImportService.ImportAsync(Arg.Any<RasterImportRequest>(), Arg.Any<IProgress<RasterImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(RasterImportResult.CreateFailure(
                call.Arg<RasterImportRequest>(), new RasterImportRefusal(BusyDetail, RasterImportFailureKind.LayerBusy))));

        await using var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRasterImportService>();
                services.AddSingleton(rasterImportService);
            });
        await fixture.InitializeAsync();
        using var content = CreateGeoTiffUpload();

        using var response = await fixture.Client.PostAsync("/api/v1/admin/import/raster", content);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(RasterImportEndpoints.LayerBusyRetryAfterSeconds));
        (await response.Content.ReadAsStringAsync()).Should().Contain(BusyDetail);
    }

    private static MultipartFormDataContent CreateGeoTiffUpload()
    {
        var file = new ByteArrayContent(CreateMinimalGeoTiffBytes());
        file.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "file", FileName = "test.tif" };
        return new MultipartFormDataContent
        {
            file,
            { new StringContent("1"), "layerId" },
            { new StringContent("test-raster"), "name" },
        };
    }

    private static async Task<string> PostGeoTiffExpecting503Async(RasterStorageUnavailableException unavailable)
    {
        var rasterImportService = CreateGeoTiffImportServiceThrowing(unavailable);
        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRasterImportService>();
                services.AddSingleton(rasterImportService);
            });

        await fixture.InitializeAsync();
        try
        {
            using var content = CreateGeoTiffUpload();
            using var response = await fixture.Client.PostAsync("/api/v1/admin/import/raster", content);

            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("Raster import request is invalid.");
            return body;
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/import/raster/{rasterId}")]
    public async Task DeleteRaster_ExistingRaster_Returns204()
    {
        var store = Substitute.For<IRasterStore>();
        store.GetRasterLayerIdAsync(42, Arg.Any<CancellationToken>()).Returns(1);
        store.DeleteRasterAsync(1, 42, Arg.Any<CancellationToken>()).Returns(true);

        var fixture = new WebAppFixture()
            .ConfigureServices(services => services.AddSingleton(store));
        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.Client.DeleteAsync("/api/v1/admin/import/raster/42");
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
            await store.Received(1).GetRasterLayerIdAsync(42, Arg.Any<CancellationToken>());
            await store.Received(1).DeleteRasterAsync(1, 42, Arg.Any<CancellationToken>());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/import/raster/{rasterId}")]
    public async Task DeleteRaster_MissingRaster_Returns404()
    {
        var store = Substitute.For<IRasterStore>();
        store.GetRasterLayerIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns((int?)null);

        var fixture = new WebAppFixture()
            .ConfigureServices(services => services.AddSingleton(store));
        await fixture.InitializeAsync();
        try
        {
            var response = await fixture.Client.DeleteAsync("/api/v1/admin/import/raster/999");
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await store.DidNotReceive().DeleteRasterAsync(Arg.Any<int>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/admin/import/raster/{rasterId}")]
    public async Task UpdateRaster_WithName_Returns200WithUpdatedMetadata()
    {
        var store = Substitute.For<IRasterStore>();
        store.GetRasterLayerIdAsync(42, Arg.Any<CancellationToken>()).Returns(1);
        store.UpdateRasterMetadataAsync(1, 42, Arg.Any<RasterMetadataUpdate>(), Arg.Any<CancellationToken>())
            .Returns(new RasterInfo
            {
                Id = 42,
                LayerId = 1,
                Name = "renamed",
                Width = 1,
                Height = 1,
                BandCount = 1,
                PixelType = "8BUI",
                CreatedAt = DateTimeOffset.UtcNow,
            });

        var fixture = new WebAppFixture()
            .ConfigureServices(services => services.AddSingleton(store));
        await fixture.InitializeAsync();
        try
        {
            using var body = new StringContent(
                """{"name":"renamed"}""", System.Text.Encoding.UTF8, "application/json");
            using var response = await fixture.Client.PatchAsync("/api/v1/admin/import/raster/42", body);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).Should().Contain("renamed");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/admin/import/raster/{rasterId}")]
    public async Task UpdateRaster_WithNoFields_Returns400()
    {
        var store = Substitute.For<IRasterStore>();

        var fixture = new WebAppFixture()
            .ConfigureServices(services => services.AddSingleton(store));
        await fixture.InitializeAsync();
        try
        {
            using var body = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            using var response = await fixture.Client.PatchAsync("/api/v1/admin/import/raster/42", body);

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // =============================================================================
    // Test data helpers
    // =============================================================================

    private static IRasterImportService CreateGeoTiffImportServiceThrowing(Exception failure)
    {
        var rasterImportService = Substitute.For<IRasterImportService>();
        rasterImportService.DetectFormat("test.tif").Returns(SupportedRasterFormat.GeoTiff);
        rasterImportService.GetSupportedExtensions().Returns([".tif"]);
        rasterImportService.ImportAsync(Arg.Any<RasterImportRequest>(), Arg.Any<IProgress<RasterImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns<Task<RasterImportResult>>(_ => throw failure);
        return rasterImportService;
    }

    internal static byte[] CreateMinimalGeoTiffBytes()
    {
        // TIFF little-endian header: "II" + version 42
        return
        [
            0x49, 0x49, 0x2A, 0x00, // TIFF little-endian magic
            0x08, 0x00, 0x00, 0x00, // Offset to first IFD
            0x00, 0x00, // IFD entry count (0 = minimal)
            0x00, 0x00, 0x00, 0x00 // Next IFD offset (0 = no more IFDs)
        ];
    }

    private static byte[] CreateTiffHeaderDeclaring(ushort width, ushort height)
    {
        byte[] tiff =
        [
            0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00,
            0x02, 0x00,
            0x00, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x01, 0x01, 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        ];
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(18, 2), width);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(30, 2), height);
        return tiff;
    }

    private static byte[] CreateMinimalPngBytes()
    {
        return
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, // PNG signature
            0x00, 0x00, 0x00, 0x0D, // IHDR chunk length
            0x49, 0x48, 0x44, 0x52, // IHDR
            0x00, 0x00, 0x00, 0x01, // Width: 1
            0x00, 0x00, 0x00, 0x01, // Height: 1
            0x08, 0x02, // Bit depth: 8, Color type: RGB
            0x00, 0x00, 0x00, // Compression, filter, interlace
            0x90, 0x77, 0x53, 0xDE, // CRC
            0x00, 0x00, 0x00, 0x00, // IEND chunk length
            0x49, 0x45, 0x4E, 0x44, // IEND
            0xAE, 0x42, 0x60, 0x82 // CRC
        ];
    }
}

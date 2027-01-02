// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public class CogImportEndpointTests : IAsyncLifetime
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
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportCog_WithEmptyFile_Returns400()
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
        content.Add(new StringContent("test-cog"), "name");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "MultipartFormDataContent owns and disposes its parts.")]
    public async Task ImportCog_WithInvalidTiffHeader_Returns415()
    {
        // Arrange — a file that claims to be COG but has no TIFF magic bytes
        using var content = new MultipartFormDataContent();
        var badBytes = new byte[] { 0x00, 0x01, 0x02, 0x03, 0x04, 0x05 };
        var fileContent = new ByteArrayContent(badBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "bad.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-cog"), "name");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportCog_WithValidTiffHeader_AcceptsFormat()
    {
        // Arrange — minimal valid TIFF header (little-endian, classic TIFF magic)
        using var content = new MultipartFormDataContent();
        var tiffBytes = CreateMinimalGeoTiffBytes();
        var fileContent = new ByteArrayContent(tiffBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "test.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-cog"), "name");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert — format signature is accepted and reaches PostGIS, which rejects the
        // empty-IFD synthetic TIFF as a raster decode error (422) rather than 400/401/404/415/500.
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("PostGIS could not process raster file");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task ImportCog_WithBigTiffHeader_AcceptsFormat()
    {
        // Arrange — BigTIFF header (little-endian, BigTIFF magic 43)
        using var content = new MultipartFormDataContent();
        var bigTiffBytes = CreateMinimalBigTiffBytes();
        var fileContent = new ByteArrayContent(bigTiffBytes);
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "file",
            FileName = "big.tif"
        };
        content.Add(fileContent);
        content.Add(new StringContent("1"), "layerId");
        content.Add(new StringContent("test-bigtiff-cog"), "name");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/import/raster", content);

        // Assert — format signature is accepted and reaches PostGIS, which rejects the
        // empty-IFD synthetic BigTIFF as a raster decode error (422) rather than 400/401/404/415/500.
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("PostGIS could not process raster file");
    }

    private static byte[] CreateMinimalGeoTiffBytes()
    {
        return
        [
            0x49, 0x49, // "II" = little-endian
            0x2A, 0x00, // TIFF magic = 42
            0x08, 0x00, 0x00, 0x00, // first IFD offset = 8
            0x00, 0x00, // IFD entry count = 0
            0x00, 0x00, 0x00, 0x00, // next IFD offset = 0
        ];
    }

    private static byte[] CreateMinimalBigTiffBytes()
    {
        return
        [
            0x49, 0x49,             // "II" = little-endian
            0x2B, 0x00,             // BigTIFF magic = 43
            0x08, 0x00,             // offset byte size = 8
            0x00, 0x00,             // always 0
            0x10, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // first IFD offset = 16
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // IFD entry count = 0
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // next IFD offset = 0
        ];
    }
}

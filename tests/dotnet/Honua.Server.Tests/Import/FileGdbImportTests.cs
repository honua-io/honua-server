// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
public sealed class FileGdbImportTests : IAsyncLifetime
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
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_WithMultiLayerFileGdbArchive_FailsWithClearLayerMessage()
    {
        // Arrange
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
        var filePath = Path.Join(AppContext.BaseDirectory, "TestData", "FileGdb", "testopenfilegdb.gdb.zip");
        var fileBytes = await File.ReadAllBytesAsync(filePath);

        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "File",
            FileName = "testopenfilegdb.gdb.zip"
        };
        content.Add(fileContent);
        content.Add(new StringContent("filegdb_import_test"), "TableName");
        content.Add(new StringContent("4326"), "TargetSrid");
        content.AddLoadMode("Replace");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/import/upload", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        var responseContent = await response.Content.ReadAsStringAsync();
        responseContent.Should().Contain("multiple feature classes");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_WithMultiLayerFileGdbArchiveAndSourceLayer_ImportsTheChosenFeatureClass()
    {
        var fileBytes = await File.ReadAllBytesAsync(Path.Join(AppContext.BaseDirectory, "TestData", "FileGdb", "testopenfilegdb.gdb.zip"));
        using var content = new MultipartFormDataContent();
        using var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "File",
            FileName = "testopenfilegdb.gdb.zip"
        };
        content.Add(fileContent);
        using var tableName = new StringContent("filegdb_chosen_layer_test");
        using var sourceLayer = new StringContent("point");
        using var sourceSrid = new StringContent("4326");
        using var targetSrid = new StringContent("4326");
        content.Add(tableName, "TableName");
        content.Add(sourceLayer, "SourceLayer");
        content.Add(sourceSrid, "SourceSrid");
        content.Add(targetSrid, "TargetSrid");
        content.AddLoadMode("Replace");

        var response = await _client.PostAsync("/api/v1/admin/import/upload", content);

        var responseContent = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseContent);
        using var json = System.Text.Json.JsonDocument.Parse(responseContent);
        json.RootElement.GetProperty("featureCount").GetInt32().Should().BePositive();
        responseContent.Should().NotContain("multiple feature classes");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_WithSparseFileGdb_ReturnsNoFeaturesFound()
    {
        // Arrange - sparse.gdb contains only system tables with no spatial features.
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
        var filePath = Path.Join(AppContext.BaseDirectory, "TestData", "FileGdb", "sparse.gdb.zip");
        var fileBytes = await File.ReadAllBytesAsync(filePath);

        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(fileBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        fileContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "File",
            FileName = "sparse.gdb.zip"
        };
        content.Add(fileContent);
        content.Add(new StringContent("filegdb_sparse_import_test"), "TableName");
        content.Add(new StringContent("4326"), "TargetSrid");
        content.AddLoadMode("Replace");

        // Act
        var response = await _client.PostAsync("/api/v1/admin/import/upload", content);

        // Assert - sparse GDB has no features, so the import is refused with the reason.
        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        var responseContent = string.Join('\n', [failure.Detail, .. failure.Warnings]);
        responseContent.Should().Contain("No features found");
        responseContent.Should().NotContain("import.source_srid_required");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_WithMultiLayerFileGdbArchive_OverwriteExisting_DoesNotMergeFeatureClasses()
    {
        // Arrange
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
        var filePath = Path.Join(AppContext.BaseDirectory, "TestData", "FileGdb", "testopenfilegdb.gdb.zip");
        var fileBytes = await File.ReadAllBytesAsync(filePath);

        // First import
        using var content1 = new MultipartFormDataContent();
        var fileContent1 = new ByteArrayContent(fileBytes);
        fileContent1.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        fileContent1.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "File",
            FileName = "testopenfilegdb.gdb.zip"
        };
        content1.Add(fileContent1);
        content1.Add(new StringContent("filegdb_overwrite_test"), "TableName");
        content1.Add(new StringContent("4326"), "TargetSrid");
        content1.AddLoadMode("Replace");

        var response1 = await _client.PostAsync("/api/v1/admin/import/upload", content1);
        response1.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var responseContent1 = await response1.Content.ReadAsStringAsync();
        responseContent1.Should().Contain("multiple feature classes");

        // Second import with overwrite
        using var content2 = new MultipartFormDataContent();
        var fileContent2 = new ByteArrayContent(fileBytes);
        fileContent2.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        fileContent2.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "File",
            FileName = "testopenfilegdb.gdb.zip"
        };
        content2.Add(fileContent2);
        content2.Add(new StringContent("filegdb_overwrite_test"), "TableName");
        content2.Add(new StringContent("4326"), "TargetSrid");
        content2.AddLoadMode("Replace");

        // Act
        var response2 = await _client.PostAsync("/api/v1/admin/import/upload", content2);

        // Assert
        response2.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        var responseContent = await response2.Content.ReadAsStringAsync();
        responseContent.Should().Contain("multiple feature classes");
    }
}

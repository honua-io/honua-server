// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Xunit.Abstractions;

namespace Honua.Server.Tests.Infrastructure.Security;

public class FileUploadSecurityTests
{
    private readonly ITestOutputHelper _output;

    public FileUploadSecurityTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("test.shp", true)]
    [InlineData("data.csv", true)]
    [InlineData("layer.geojson", true)]
    [InlineData("archive.zip", true)]
    [InlineData("malware.exe", false)]
    [InlineData("script.bat", false)]
    [InlineData("virus.scr", false)]
    [InlineData("trojan.com", false)]
    [SecurityTest]
    public void ValidateFileName_VariousExtensions_ReturnsExpectedResult(string fileName, bool shouldBeValid)
    {
        // Act
        var result = FileUploadSecurity.ValidateFileName(fileName);

        // Assert
        Assert.Equal(shouldBeValid, result.IsValid);
        if (!shouldBeValid)
        {
            Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
        }

        _output.WriteLine($"File '{fileName}': {(result.IsValid ? "Valid" : $"Invalid - {result.ErrorMessage}")}");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("../../etc/passwd", false)]
    [InlineData("../config.txt", false)]
    [InlineData("folder/file.csv", false)]
    [InlineData("C:\\Windows\\system32\\evil.exe", false)]
    [InlineData("normal_file.shp", true)]
    [SecurityTest]
    public void ValidateFileName_PathTraversal_RejectsUnsafeNames(string fileName, bool shouldBeValid)
    {
        // Act
        var result = FileUploadSecurity.ValidateFileName(fileName);

        // Assert
        Assert.Equal(shouldBeValid, result.IsValid);
        if (!shouldBeValid)
        {
            Assert.Contains("invalid path characters", result.ErrorMessage);
        }

        _output.WriteLine($"Path traversal test '{fileName}': {(result.IsValid ? "Valid" : $"Invalid - {result.ErrorMessage}")}");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("C:\\fakepath\\layer.gpkg")]
    [InlineData("C:/fakepath/layer.gpkg")]
    [SecurityTest]
    public void ValidateFileName_BrowserFakePath_AcceptsFile(string fileName)
    {
        // Act
        var result = FileUploadSecurity.ValidateFileName(fileName);

        // Assert
        Assert.True(result.IsValid);

        _output.WriteLine($"Fake path test '{fileName}': Valid");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(".csv", true)]
    [InlineData(".geojson", true)]
    [InlineData(".shp", true)]
    [InlineData(".fgb", true)]
    [InlineData(".exe", false)]
    [InlineData(".js", false)]
    [InlineData(".vbs", false)]
    [SecurityTest]
    public void ValidateFileExtension_VariousExtensions_ReturnsExpectedResult(string extension, bool shouldBeValid)
    {
        // Arrange
        var fileName = "test" + extension;

        // Act
        var result = FileUploadSecurity.ValidateFileExtension(fileName);

        // Assert
        Assert.Equal(shouldBeValid, result.IsValid);

        _output.WriteLine($"Extension '{extension}': {(result.IsValid ? "Allowed" : "Blocked")}");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("text/csv", true)]
    [InlineData("application/geo+json", true)]
    [InlineData("application/zip", true)]
    [InlineData("application/octet-stream", true)]
    [InlineData("application/vnd.flatgeobuf", true)]
    [InlineData("application/x-flatgeobuf", true)]
    [InlineData("application/flatgeobuf", true)]
    [InlineData("application/x-executable", false)]
    [InlineData("text/html", false)]
    [InlineData("application/javascript", false)]
    [SecurityTest]
    public void ValidateMimeType_VariousTypes_ReturnsExpectedResult(string mimeType, bool shouldBeValid)
    {
        // Act
        var result = FileUploadSecurity.ValidateMimeType(mimeType);

        // Assert
        Assert.Equal(shouldBeValid, result.IsValid);

        _output.WriteLine($"MIME type '{mimeType}': {(result.IsValid ? "Allowed" : "Blocked")}");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(1024, true)]              // 1KB
    [InlineData(1024 * 1024, true)]       // 1MB
    [InlineData(50 * 1024 * 1024, true)]  // 50MB
    [InlineData(101 * 1024 * 1024, false)] // 101MB (over limit)
    [InlineData(0, false)]                 // Empty file
    [InlineData(-1, false)]                // Invalid size
    [SecurityTest]
    public void ValidateFileSize_VariousSizes_ReturnsExpectedResult(long fileSize, bool shouldBeValid)
    {
        // Act
        var result = FileUploadSecurity.ValidateFileSize(fileSize);

        // Assert
        Assert.Equal(shouldBeValid, result.IsValid);

        _output.WriteLine($"File size {fileSize:N0} bytes: {(result.IsValid ? "Allowed" : "Blocked")}");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    [SecurityTest]
    public async Task ValidateFileContent_MaliciousExecutable_RejectsFile()
    {
        var mockFile = CreateMockFormFile("malware.csv", "text/csv", UploadContentSignatureTests.PortableExecutable());

        // Act
        var result = await FileUploadSecurity.ValidateFileAsync(mockFile);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains("malicious signature", result.ErrorMessage);

        _output.WriteLine($"Malicious content detection: {result.ErrorMessage}");
    }

    [UnitTest]
    [SecurityTest]
    public async Task ValidateFileContent_ScriptContentInDataFile_AcceptsFile()
    {
        var scriptContent = System.Text.Encoding.UTF8.GetBytes("Name,Value\n<script>alert('xss')</script>,123");
        var mockFile = CreateMockFormFile("data.csv", "text/csv", scriptContent);

        var result = await FileUploadSecurity.ValidateFileAsync(mockFile);

        Assert.True(result.IsValid);
    }

    [UnitTest]
    [SecurityTest]
    public async Task ValidateFileContent_ScriptContentInHtml_RejectsFile()
    {
        var scriptContent = Encoding.UTF8.GetBytes("<html><script>alert('xss')</script></html>");

        // Extension allowlisting rejects .html before content inspection. This test
        // drives the content scanner, which is what reports script content.
        var result = await FileUploadSecurity.ValidateFileContentAsync(
            "page.html",
            "text/html",
            scriptContent.Length,
            () => new MemoryStream(scriptContent, writable: false),
            maxScanSizeBytes: null);

        Assert.False(result.IsValid);
        Assert.Contains("dangerous script content", result.ErrorMessage);
    }


    [UnitTest]
    [SecurityTest]
    public async Task ValidateFileContent_ScriptContentPastConfiguredBinaryScanLimit_AcceptsDataFile()
    {
        const int scanLimit = 1024;
        var prefix = new string('A', scanLimit + 128);
        var payload = Encoding.UTF8.GetBytes(prefix + "<script>alert('late')</script>");

        var result = await FileUploadSecurity.ValidateFileContentAsync(
            "data.csv",
            "text/csv",
            payload.Length,
            () => new MemoryStream(payload, writable: false),
            scanLimit);

        Assert.True(result.IsValid);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    [SecurityTest]
    public async Task ValidateFileContent_LegitimateCSV_AcceptsFile()
    {
        // Arrange - Create a legitimate CSV file
        var csvContent = System.Text.Encoding.UTF8.GetBytes("Name,Latitude,Longitude\nPoint A,40.7128,-74.0060\nPoint B,34.0522,-118.2437");
        var mockFile = CreateMockFormFile("data.csv", "text/csv", csvContent);

        // Act
        var result = await FileUploadSecurity.ValidateFileAsync(mockFile);

        // Assert
        Assert.True(result.IsValid);

        _output.WriteLine("Legitimate CSV file validated successfully");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("file<script>.csv")]
    [InlineData("data\x00file.csv")]
    [InlineData("test\x1f.csv")]
    [InlineData("file\"name.csv")]
    [SecurityTest]
    public void ValidateFileName_DangerousCharacters_RejectsFile(string fileName)
    {
        // Act
        var result = FileUploadSecurity.ValidateFileName(fileName);

        // Assert
        Assert.False(result.IsValid);
        Assert.Contains("invalid characters", result.ErrorMessage);

        _output.WriteLine($"Dangerous character test '{fileName}': Rejected - {result.ErrorMessage}");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    [SecurityTest]
    public void SanitizeFileName_VeryLongExtension_DoesNotThrow()
    {
        // Arrange - extension longer than 200 chars
        var longExtension = "." + new string('x', 250);
        var fileName = "file" + longExtension;

        // Act - should not throw ArgumentOutOfRangeException
        var sanitizedName = FileUploadSecurity.SanitizeFileName(fileName);

        // Assert
        Assert.False(string.IsNullOrWhiteSpace(sanitizedName));
        _output.WriteLine($"Sanitized long extension: '{sanitizedName}' (length={sanitizedName.Length})");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    [SecurityTest]
    public void SanitizeFileName_DangerousName_ReturnsSafeName()
    {
        // Arrange
        var dangerousName = "../../system<>file\x00.csv";

        // Act
        var sanitizedName = FileUploadSecurity.SanitizeFileName(dangerousName);

        // Assert
        Assert.DoesNotContain("..", sanitizedName);
        Assert.DoesNotContain("<", sanitizedName);
        Assert.DoesNotContain(">", sanitizedName);
        Assert.DoesNotContain(sanitizedName, c => char.IsControl(c));
        Assert.False(string.IsNullOrWhiteSpace(sanitizedName));

        _output.WriteLine($"Sanitized '{dangerousName}' to '{sanitizedName}'");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    [SecurityTest]
    public async Task ScanContentAsync_StorageFailsDuringTheTextScan_PropagatesTheFailure()
    {
        var open = FailAfterTheSignatureRead();

        await Assert.ThrowsAsync<IOException>(
            () => FileUploadSecurity.ScanContentAsync("notes.html", scanLimit: 4, () => Task.FromResult(open())));
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    [SecurityTest]
    public async Task ValidateFileContentAsync_StorageFailsDuringTheTextScan_FailsClosed()
    {
        var result = await FileUploadSecurity.ValidateFileContentAsync(
            "notes.html", "text/html", fileSize: 4, FailAfterTheSignatureRead(), maxScanSizeBytes: null);

        Assert.False(result.IsValid);
    }

    [UnitTest]
    [SecurityTest]
    public async Task ValidateFileContent_BinaryPayloadPast8KiBWithinConfiguredScanLimit_RejectsFile()
    {
        var payload = new byte[12_288];
        Array.Fill(payload, (byte)'A');
        payload[10_000] = 0;
        payload[10_001] = 0;

        var withinLimit = await FileUploadSecurity.ValidateFileContentAsync(
            "data.csv", "text/csv", payload.Length, () => new MemoryStream(payload, false), maxScanSizeBytes: 16_384);
        var cappedAt8KiB = await FileUploadSecurity.ValidateFileContentAsync(
            "data.csv", "text/csv", payload.Length, () => new MemoryStream(payload, false), maxScanSizeBytes: 8_192);

        Assert.False(withinLimit.IsValid);
        Assert.Equal(UploadContentSignature.NotTextMessage, withinLimit.ErrorMessage);
        Assert.True(cappedAt8KiB.IsValid);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData("parcels.tsv", "text/tab-separated-values", "id\tname\n1\talpha\n")]
    [InlineData("parcels.gml", "application/gml+xml", "<FeatureCollection></FeatureCollection>")]
    public async Task ValidateFileAsync_TsvAndGmlWithRegisteredMimeTypes_AcceptsFile(
        string fileName, string contentType, string body)
    {
        var mockFile = CreateMockFormFile(fileName, contentType, Encoding.UTF8.GetBytes(body));

        var result = await FileUploadSecurity.ValidateFileAsync(mockFile);

        Assert.True(result.IsValid, result.ErrorMessage);
    }

    [UnitTheory]
    [SecurityTest]
    [InlineData(".shp", "application/octet-stream"), InlineData(".dbf", "application/octet-stream"), InlineData(".shx", "application/octet-stream")]
    [InlineData(".prj", "text/plain"), InlineData(".cpg", "text/plain"), InlineData(".sbn", "application/octet-stream")]
    [InlineData(".sbx", "application/octet-stream"), InlineData(".fbn", "application/octet-stream"), InlineData(".fbx", "application/octet-stream")]
    [InlineData(".zip", "application/zip"), InlineData(".csv", "text/csv"), InlineData(".tsv", "text/tab-separated-values")]
    [InlineData(".txt", "text/plain"), InlineData(".xls", "application/vnd.ms-excel"), InlineData(".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData(".geojson", "application/geo+json"), InlineData(".json", "application/json"), InlineData(".esrijson", "application/json")]
    [InlineData(".gpkg", "application/geopackage+sqlite3"), InlineData(".wkt", "application/wkt"), InlineData(".wkb", "application/octet-stream")]
    [InlineData(".gpx", "application/gpx+xml"), InlineData(".kml", "application/vnd.google-earth.kml+xml"), InlineData(".kmz", "application/vnd.google-earth.kmz")]
    [InlineData(".gml", "application/gml+xml"), InlineData(".xml", "application/xml"), InlineData(".tab", "text/plain")]
    [InlineData(".mif", "text/plain"), InlineData(".mid", "text/plain"), InlineData(".gdb", "application/octet-stream")]
    [InlineData(".parquet", "application/vnd.apache.parquet"), InlineData(".geoparquet", "application/vnd.apache.parquet"), InlineData(".fgb", "application/vnd.flatgeobuf")]
    [InlineData(".tif", "image/tiff"), InlineData(".tiff", "image/geotiff"), InlineData(".png", "image/png")]
    [InlineData(".jpg", "image/jpeg"), InlineData(".jpeg", "image/jpeg"), InlineData(".pgw", "text/plain")]
    [InlineData(".jgw", "text/plain"), InlineData(".tfw", "text/plain"), InlineData(".wld", "text/plain")]
    public void ValidateMimeType_EveryAllowedExtension_AcceptsRegisteredMimeType(string extension, string mimeType)
    {
        Assert.True(FileUploadSecurity.ValidateFileExtension("sample" + extension).IsValid);
        Assert.True(FileUploadSecurity.ValidateMimeType(mimeType).IsValid);
    }

    private static Func<Stream> FailAfterTheSignatureRead()
    {
        var opened = 0;
        return () => opened++ == 0 ? new MemoryStream("text"u8.ToArray()) : new UnreadableStream();
    }

    private sealed class UnreadableStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException("storage went away");
    }

    private static FormFile CreateMockFormFile(string fileName, string contentType, byte[] content)
    {
        // Ownership transfers to the returned FormFile, which the caller uses/disposes as needed.
        var stream = new Honua.TestKit.CallerOwnedMemoryStream(content);
        return new FormFile(stream, 0, content.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = contentType
        };
    }
}

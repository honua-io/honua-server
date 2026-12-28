// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Raster;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresRasterImportAdmissionTests
{
    [Fact]
    public async Task ImportAsync_FileAboveDirectPayloadLimit_RejectsBeforeOpeningDatabase()
    {
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-{Guid.NewGuid():N}.tif");
        try
        {
            await using (var file = new FileStream(
                filePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.Asynchronous))
            {
                await file.WriteAsync(new byte[] { 0x49, 0x49, 0x2A, 0x00 });
                file.SetLength(FileSizeConstants.MaxDirectRasterImportSize + 1);
            }

            var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
            var service = new PostgresRasterImportService(
                connectionProvider,
                Substitute.For<ICrsDetectionService>(),
                NullLogger<PostgresRasterImportService>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance);

            var result = await service.ImportAsync(new RasterImportRequest
            {
                LayerId = 1,
                Name = "oversized",
                FilePath = filePath,
                FileName = "oversized.tif",
                Format = SupportedRasterFormat.GeoTiff,
                TileZoomLevels = [],
                OverviewFactors = []
            });

            result.Success.Should().BeFalse();
            result.FailureKind.Should().Be(RasterImportFailureKind.TooLarge);
            result.ErrorMessage.Should().Contain("50 MiB").And.NotBe("Import failed.");
            await connectionProvider.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [Theory]
    [InlineData("notes.tif", SupportedRasterFormat.GeoTiff, "is not a TIFF file")]
    [InlineData("notes.png", SupportedRasterFormat.PngWorldFile, "is not a PNG file")]
    public async Task ImportAsync_ContentWithoutFormatSignature_RefusesAsUnsupportedContent(
        string fileName, SupportedRasterFormat format, string expectedDetail)
    {
        var result = await ImportBytesAsync("hello"u8.ToArray(), fileName, format);

        result.Result.Success.Should().BeFalse();
        result.Result.FailureKind.Should().Be(RasterImportFailureKind.UnsupportedContent);
        result.Result.ErrorMessage.Should().Contain($"'{fileName}' {expectedDetail}");
        await result.ConnectionProvider.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
    }

    [Fact]
    public async Task ImportAsync_TiffAbovePixelCeiling_RefusesBeforeOpeningDatabase()
    {
        var result = await ImportBytesAsync(
            RasterImportDimensionsTests.ClassicTiffHeader(width: 8192, height: 8192), "large.tif", SupportedRasterFormat.GeoTiff);

        result.Result.Success.Should().BeFalse();
        result.Result.FailureKind.Should().Be(RasterImportFailureKind.TooLarge);
        result.Result.ErrorMessage.Should().Contain("8192 x 8192 pixels").And.Contain("16,777,216").And.Contain("cloud raster");
        await result.ConnectionProvider.DidNotReceiveWithAnyArgs().OpenConnectionAsync(default);
    }

    private static async Task<(RasterImportResult Result, IAdoNetDatabaseConnectionProvider ConnectionProvider)> ImportBytesAsync(
        byte[] content, string fileName, SupportedRasterFormat format)
    {
        var filePath = Path.Join(Path.GetTempPath(), $"honua-raster-{Guid.NewGuid():N}{Path.GetExtension(fileName)}");
        await File.WriteAllBytesAsync(filePath, content);
        try
        {
            var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
            var service = new PostgresRasterImportService(
                connectionProvider,
                Substitute.For<ICrsDetectionService>(),
                NullLogger<PostgresRasterImportService>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance);

            var result = await service.ImportAsync(new RasterImportRequest
            {
                LayerId = 1,
                Name = "refused",
                FilePath = filePath,
                FileName = fileName,
                Format = format,
                WorldFileContent = "1\n0\n0\n-1\n0\n0",
                TileZoomLevels = [],
                OverviewFactors = []
            });
            return (result, connectionProvider);
        }
        finally
        {
            File.Delete(filePath);
        }
    }
}

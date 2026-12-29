// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using FluentAssertions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.FileStorage;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO.Esri;

namespace Honua.Server.Tests.Import;

[Collection("Emulators")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class AwsS3ShapefileImportTests : IAsyncLifetime
{
    private const string BucketEnv = "HONUA_TEST_S3_BUCKET";
    private const string RegionEnv = "HONUA_TEST_S3_REGION";
    private const string AccessKeyEnv = "HONUA_TEST_S3_ACCESS_KEY";
    private const string SecretKeyEnv = "HONUA_TEST_S3_SECRET_KEY";
    private const string ServiceUrlEnv = "HONUA_TEST_S3_SERVICE_URL";
    private const string ForcePathStyleEnv = "HONUA_TEST_S3_FORCE_PATH_STYLE";

    private WebAppFixture _fixture = null!;
    private AwsS3Options _options = null!;

    public async Task InitializeAsync()
    {
        _options = GetAwsOptionsOrSkip();
        _fixture = new WebAppFixture()
            .ConfigureServices(services => ConfigureAwsStorage(services, _options));
        await _fixture.InitializeAsync();
        await EnsureBucketExistsAsync(_options);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [EmulatorTest(BucketEnv, RegionEnv, AccessKeyEnv, SecretKeyEnv, ServiceUrlEnv, ForcePathStyleEnv)]
    public async Task Import_ZippedShapefile_UsingAwsS3_Completes()
    {
        var (payload, expectedFeatureCount) = ShapefileImportTestHelpers.GetShapefileZipPayload();
        var tableName = $"aws_shp_{Guid.NewGuid().ToString("N")[..8]}";

        var storage = _fixture.Services.GetRequiredService<ICloudFileStorage>();
        var importService = _fixture.Services.GetRequiredService<IFileImportService>();

        var result = await ShapefileImportTestHelpers.UploadAndImportAsync(
            storage,
            importService,
            payload,
            "aws-shapefile.zip",
            tableName);

        ShapefileImportTestHelpers.AssertCompleted(result, tableName, expectedFeatureCount);
    }

    private static AwsS3Options GetAwsOptionsOrSkip()
    {
        return new AwsS3Options
        {
            BucketName = GetRequiredEnv(BucketEnv),
            Region = GetRequiredEnv(RegionEnv),
            AccessKeyId = GetRequiredEnv(AccessKeyEnv),
            SecretAccessKey = GetRequiredEnv(SecretKeyEnv),
            ServiceUrl = Environment.GetEnvironmentVariable(ServiceUrlEnv),
            ForcePathStyle = bool.TryParse(Environment.GetEnvironmentVariable(ForcePathStyleEnv), out var parsed)
                && parsed
        };
    }

    private static string GetRequiredEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Environment variable '{name}' is required for S3 emulator tests.");
        }

        return value;
    }

    private static void ConfigureAwsStorage(IServiceCollection services, AwsS3Options options)
    {
        services.RemoveAll<ICloudFileStorage>();
        services.RemoveAll<IOptions<CloudStorageOptions>>();
        services.AddSingleton<IOptions<CloudStorageOptions>>(Options.Create(new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AwsS3,
            AwsS3 = options
        }));
        services.AddSingleton<ICloudFileStorage, AwsS3FileStorage>();
    }

    private static async Task EnsureBucketExistsAsync(AwsS3Options options)
    {
        using var client = CreateClient(options);
        var exists = await AmazonS3Util.DoesS3BucketExistV2Async(client, options.BucketName);
        if (!exists)
        {
            await client.PutBucketAsync(new PutBucketRequest
            {
                BucketName = options.BucketName
            });
        }
    }

    private static AmazonS3Client CreateClient(AwsS3Options options)
    {
        var config = new AmazonS3Config
        {
            RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(options.Region),
            ForcePathStyle = options.ForcePathStyle
        };

        if (!string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            config.ServiceURL = options.ServiceUrl;
        }

        return new AmazonS3Client(options.AccessKeyId, options.SecretAccessKey, config);
    }
}

[Collection("Emulators")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class AzureBlobShapefileImportTests : IAsyncLifetime
{
    private const string ConnectionStringEnv = "HONUA_TEST_AZURE_BLOB_CONNECTION_STRING";
    private const string ContainerEnv = "HONUA_TEST_AZURE_BLOB_CONTAINER";

    private WebAppFixture _fixture = null!;
    private AzureBlobOptions _options = null!;

    public async Task InitializeAsync()
    {
        _options = GetAzureOptionsOrSkip();
        _fixture = new WebAppFixture()
            .ConfigureServices(services => ConfigureAzureStorage(services, _options));
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [EmulatorTest(ConnectionStringEnv, ContainerEnv)]
    public async Task Import_ZippedShapefile_UsingAzureBlob_Completes()
    {
        var (payload, expectedFeatureCount) = ShapefileImportTestHelpers.GetShapefileZipPayload();
        var tableName = $"az_shp_{Guid.NewGuid().ToString("N")[..8]}";

        var storage = _fixture.Services.GetRequiredService<ICloudFileStorage>();
        var importService = _fixture.Services.GetRequiredService<IFileImportService>();

        var result = await ShapefileImportTestHelpers.UploadAndImportAsync(
            storage,
            importService,
            payload,
            "azure-shapefile.zip",
            tableName);

        ShapefileImportTestHelpers.AssertCompleted(result, tableName, expectedFeatureCount);
    }

    private static AzureBlobOptions GetAzureOptionsOrSkip()
    {
        return new AzureBlobOptions
        {
            ConnectionString = GetRequiredEnv(ConnectionStringEnv),
            ContainerName = GetRequiredEnv(ContainerEnv)
        };
    }

    private static string GetRequiredEnv(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Environment variable '{name}' is required for Azure emulator tests.");
        }

        return value;
    }

    private static void ConfigureAzureStorage(IServiceCollection services, AzureBlobOptions options)
    {
        services.RemoveAll<ICloudFileStorage>();
        services.RemoveAll<IOptions<CloudStorageOptions>>();
        services.AddSingleton<IOptions<CloudStorageOptions>>(Options.Create(new CloudStorageOptions
        {
            Provider = CloudStorageProvider.AzureBlob,
            AzureBlob = options
        }));
        services.AddSingleton<ICloudFileStorage, AzureBlobFileStorage>();
    }
}

internal static class ShapefileImportTestHelpers
{
    private const string UseBundledShapefileEnv = "HONUA_TEST_USE_BUNDLED_SHAPEFILE";
    private const string ShapefileZipFileName = "Extreme_Tsunami_Evacuation_Zones.zip";

    internal static (byte[] payload, int? expectedFeatureCount) GetShapefileZipPayload()
    {
        var useBundled = bool.TryParse(Environment.GetEnvironmentVariable(UseBundledShapefileEnv), out var flag) && flag;
        // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
        var bundledPath = Path.Join(AppContext.BaseDirectory, "TestData", ShapefileZipFileName);
        if (useBundled && File.Exists(bundledPath))
        {
            return (File.ReadAllBytes(bundledPath), null);
        }

        return CreateSampleShapefileZip();
    }

    internal static void AssertCompleted(ImportResult result, string tableName, int? expectedFeatureCount)
    {
        result.Success.Should().BeTrue();
        result.TableName.Should().Be(tableName);
        result.Format.Should().Be(SupportedFileFormat.Shapefile);

        if (expectedFeatureCount.HasValue)
        {
            result.FeatureCount.Should().Be(expectedFeatureCount.Value);
        }
    }

    private static (byte[] payload, int? expectedFeatureCount) CreateSampleShapefileZip()
    {
        // Path.Combine args are a temp-root plus a generated relative folder name; no rooted-segment risk.
        var tempDir = Path.Join(Path.GetTempPath(), $"honua-test-shp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Path.Combine args are relative test fixture fragments; no rooted-segment risk.
            var shpPath = Path.Join(tempDir, "sample.shp");
            var geometryFactory = new GeometryFactory(new PrecisionModel(), 4326);
            var features = new List<IFeature>
            {
                new Feature(geometryFactory.CreatePoint(new Coordinate(-122.4, 37.7)),
                    new AttributesTable { { "name", "One" }, { "id", 1 } }),
                new Feature(geometryFactory.CreatePoint(new Coordinate(-122.5, 37.8)),
                    new AttributesTable { { "name", "Two" }, { "id", 2 } })
            };

            const string projection = "GEOGCS[\"WGS 84\",DATUM[\"WGS_1984\",SPHEROID[\"WGS 84\",6378137,298.257223563]],PRIMEM[\"Greenwich\",0],UNIT[\"degree\",0.0174532925199433]]";
            Shapefile.WriteAllFeatures(features, shpPath, projection, Encoding.UTF8);

            using var zipStream = new MemoryStream();
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                // Not rewritten as .Select(...): the loop has side effects (archive entry
                // creation, stream copy) beyond the extension-to-path mapping, and an early
                // skip for missing sidecar files.
                foreach (var path in (new[] { ".shp", ".shx", ".dbf", ".prj" }).Select(extension => Path.ChangeExtension(shpPath, extension)))
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var entry = archive.CreateEntry(Path.GetFileName(path), CompressionLevel.Optimal);
                    using var entryStream = entry.Open();
                    using var fileStream = File.OpenRead(path);
                    fileStream.CopyTo(entryStream);
                }
            }

            return (zipStream.ToArray(), features.Count);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException ex)
            {
                // Best-effort cleanup: ignore if the temp directory is transiently locked.
                System.Diagnostics.Debug.WriteLine($"Failed to delete temp shapefile directory '{tempDir}': {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                // Best-effort cleanup: ignore permission issues on transient test files.
                System.Diagnostics.Debug.WriteLine($"Failed to delete temp shapefile directory '{tempDir}': {ex.Message}");
            }
        }
    }

    internal static async Task<ImportResult> UploadAndImportAsync(
        ICloudFileStorage storage,
        IFileImportService importService,
        byte[] payload,
        string fileName,
        string tableName)
    {
        await using var stream = new MemoryStream(payload);
        var uploadRequest = new FileUploadRequest
        {
            Content = stream,
            FileName = fileName,
            ContentType = "application/zip",
            SizeBytes = payload.Length,
            TimeToLive = TimeSpan.FromHours(1),
            Folder = "imports"
        };

        var uploadResult = await storage.UploadAsync(uploadRequest);
        if (!uploadResult.Success || uploadResult.File == null)
        {
            throw new InvalidOperationException($"Upload failed: {uploadResult.ErrorMessage ?? "Unknown error"}");
        }

        var cloudFileId = uploadResult.File.FileId;

        try
        {
            var importRequest = new ImportRequest
            {
                CloudFileId = cloudFileId,
                FileName = fileName,
                TableName = tableName,
                SourceSrid = 4326,
                TargetSrid = 4326,
                LoadMode = ImportLoadMode.Replace
            };

            return await importService.ImportFileAsync(importRequest);
        }
        finally
        {
            await storage.DeleteAsync(cloudFileId);
        }
    }
}

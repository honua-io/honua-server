// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Cog;

[Collection("Database")]
[Protocol(TestProtocols.Cog)]
[Operation(Operations.CogAdmin)]
public class CogEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public CogEndpointTests()
    {
        // Storage layers 1 and 2 each have one publication. Storage layer 3 is deliberately
        // published by two services to exercise the fail-closed boundary. Service layer
        // indexes (11 to 15) never coincide with a storage layer id.
        var builder = new TestMetadataV2GraphBuilder();
        for (var storageLayerId = 1; storageLayerId <= 4; storageLayerId++)
        {
            var resourceId = $"cog-resource-{storageLayerId}";
            var bindingId = $"cog-binding-{storageLayerId}";
            var serviceId = $"cog-service-{storageLayerId}";
            builder
                .AddResource(resourceId, resourceId, MetadataV2ObjectType.RasterDataset)
                .AddStorageBinding(bindingId, resourceId, $"rasters:{storageLayerId}", storageLayerId: storageLayerId)
                .AddService(serviceId, serviceId, protocols: [ServiceProtocols.ImageServer])
                .AddPublication($"cog-publication-{storageLayerId}", serviceId, resourceId,
                    layerIndex: storageLayerId + 10, storageBindingId: bindingId,
                    publicationType: MetadataV2LayerType.EsriImageLayer);
        }
        builder.AddPublication("cog-publication-3-shared", "cog-service-4", "cog-resource-3",
            layerIndex: 15, storageBindingId: "cog-binding-3", publicationType: MetadataV2LayerType.EsriImageLayer);
        var graph = builder.BuildProvider();
        _fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IMetadataV2GraphProvider>();
            services.RemoveAll<IMetadataV2GraphStore>();
            services.AddSingleton<IMetadataV2GraphProvider>(graph);
            services.AddSingleton<IMetadataV2GraphStore>(graph);
            services.RemoveAll<ICloudRangeReader>();
            services.AddSingleton(CreateRangeReaderWithUtmObject());
            services.RemoveAll<ICogMetadataReader>();
            services.AddSingleton(CreateMetadataReaderWithUtmObject());
        });
    }

    private const string UtmObjectKey = "utm-drone.tif";
    private const string Int64UtmObjectKey = "utm-counts.tif";
    private const string RotatedObjectKey = "rotated.tif";

    // Only the UTM, int64 and rotated objects can be read; every other object stays unscanned at registration.
    private static ICloudRangeReader CreateRangeReaderWithUtmObject()
    {
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 0 });
        reader.GetObjectMetadataAsync("test-bucket", UtmObjectKey, Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 4096, ETag = "utm-etag" });
        reader.GetObjectMetadataAsync("test-bucket", Int64UtmObjectKey, Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 4096, ETag = "utm-counts-etag" });
        reader.GetObjectMetadataAsync("test-bucket", RotatedObjectKey, Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata { SizeBytes = 4096, ETag = "rotated-etag" });
        return reader;
    }

    private static ICogMetadataReader CreateMetadataReaderWithUtmObject()
    {
        var metadataReader = Substitute.For<ICogMetadataReader>();
        var utm = new CogMetadata(
            Width: 512,
            Height: 512,
            BandCount: 3,
            PixelType: "uint8",
            Srid: 32610,
            Compression: "DEFLATE",
            TileWidth: 256,
            TileHeight: 256,
            OverviewLevels: [new CogOverviewLevel(0, 512, 512, 8, [64, 128, 192, 256], [64, 64, 64, 64])],
            Extent: new RasterExtent { XMin = 500000, YMin = 4100000, XMax = 500512, YMax = 4100512, Srid = 32610 },
            PhotometricInterpretation: 2);
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "test-bucket", UtmObjectKey, Arg.Any<CancellationToken>())
            .Returns(utm);
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "test-bucket", Int64UtmObjectKey, Arg.Any<CancellationToken>())
            .Returns(utm with { PixelType = "int64", BitsPerSample = 64, BandCount = 1, PhotometricInterpretation = 1 });
        metadataReader.ReadMetadataAsync(Arg.Any<ICloudRangeReader>(), "test-bucket", RotatedObjectKey, Arg.Any<CancellationToken>())
            .Returns<CogMetadata>(_ => throw new InvalidDataException("COG ModelTransformation is rotated."));
        return metadataReader;
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_UnreadableHeader_Returns422WithoutParserDetail()
    {
        using var response = await RegisterObjectAsync(layerId: 1, RotatedObjectKey);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("code").GetString().Should().Be("COG_INVALID_SOURCE");
        body.Should().NotContain("ModelTransformation");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_UtmSourceOnManagedOnlyInstall_IsAccepted()
    {
        using var response = await RegisterObjectAsync(layerId: 1, UtmObjectKey);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        (await ListStoredRegistrationsAsync(1)).Should().Contain(registration => registration.ObjectKey == UtmObjectKey);
    }

    // protects=a source neither tile path can serve is refused at registration; fails_when=int64 samples register;
    // no_claim=which GDAL command converts the file.
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_UnreprojectableSampleType_Returns422WithoutGdalPromotion()
    {
        using var response = await RegisterObjectAsync(layerId: 1, Int64UtmObjectKey);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("code").GetString().Should().Be("COG_UNSUPPORTED_SAMPLE_TYPE");
        problem.RootElement.TryGetProperty("promotion", out _).Should().BeFalse(
            "a managed-only install has no native worker to run the GDAL promotion");
        (await ListStoredRegistrationsAsync(1)).Should().NotContain(registration => registration.ObjectKey == Int64UtmObjectKey);
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithMissingName_Returns400()
    {
        // Arrange
        var request = new
        {
            layerId = 1,
            name = "",
            provider = "AwsS3",
            bucket = "test-bucket",
            objectKey = "test.tif"
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithLocalProvider_Returns400()
    {
        // Arrange — Local provider is not valid for COG serving
        var request = new
        {
            layerId = 1,
            name = "test-cog",
            provider = "Local",
            bucket = "test-bucket",
            objectKey = "test.tif"
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithUndefinedProviderValue_Returns400()
    {
        var request = new
        {
            layerId = 1,
            name = "test-cog",
            provider = 99,
            bucket = "test-bucket",
            objectKey = "test.tif"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTheory]
    [InlineData("name", "bad\r\n[ERR] forged")]
    [InlineData("description", "desc\r\nforged")]
    [InlineData("bucket", "../../169.254.169.254/latest/meta-data/")]
    [InlineData("bucket", "http://169.254.169.254/latest")]
    [InlineData("bucket", "<script>alert(1)</script>")]
    [InlineData("bucket", "test-bucket\r\nforged")]
    [InlineData("bucket", ".")]
    [InlineData("objectKey", "../../etc/passwd")]
    [InlineData("objectKey", "/leading/slash.tif")]
    [InlineData("objectKey", "back\\slash.tif")]
    [InlineData("objectKey", "file:///etc/passwd")]
    [InlineData("objectKey", "http://169.254.169.254/latest/meta-data/")]
    [InlineData("objectKey", "test\r\nforged.tif")]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithUnsafeInputFields_Returns400BeforeLayerLookup(string field, string value)
    {
        // Use a non-existent layerId (99999) to verify validation rejects with 400 before layer lookup (404).
        var request = new
        {
            layerId = 99999,
            name = field == "name" ? value : "valid-cog",
            description = field == "description" ? value : null,
            provider = "AwsS3",
            bucket = field == "bucket" ? value : "test-bucket",
            objectKey = field == "objectKey" ? value : "test.tif"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithOverLengthFields_Returns400()
    {
        var request = new
        {
            layerId = 99999,
            name = new string('a', 256),
            provider = "AwsS3",
            bucket = "test-bucket",
            objectKey = "test.tif"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithMissingLayer_Returns404()
    {
        var request = new
        {
            layerId = 99999,
            name = "missing-layer-cog",
            provider = "AwsS3",
            bucket = "test-bucket",
            objectKey = "missing-layer.tif"
        };

        var response = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithAmbiguousStorageLayer_Returns404WithoutRegistration()
    {
        using var response = await RegisterObjectAsync(layerId: 3, "ambiguous.tif");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListStoredRegistrationsAsync(3)).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_WithServiceLayerIndex_Returns400WithoutRegistration()
    {
        using var response = await RegisterObjectAsync(layerId: 11, "index.tif");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("layerId must be a storage layer id");
        (await ListStoredRegistrationsAsync(11)).Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/cloud-rasters")]
    public async Task ListCogs_WithServiceLayerIndex_Returns400()
    {
        using var response = await _client.GetAsync("/api/v1/admin/cloud-rasters?layerId=11");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("layerId must be a storage layer id");
    }

    private Task<HttpResponseMessage> RegisterObjectAsync(int layerId, string objectKey)
        => _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", new
        {
            layerId,
            name = Path.GetFileNameWithoutExtension(objectKey),
            provider = "AwsS3",
            bucket = "test-bucket",
            objectKey,
        });

    private async Task<Honua.Core.Features.Raster.Domain.CogRegistration[]> ListStoredRegistrationsAsync(int layerId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<Honua.Core.Features.Raster.Abstractions.ICogStore>();
        return await store.ListByLayerAsync(layerId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/cloud-rasters")]
    public async Task ListCogs_WithoutLayerId_Returns400()
    {
        // Act
        var response = await _client.GetAsync("/api/v1/admin/cloud-rasters");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/cloud-rasters/{id}")]
    public async Task GetCog_WithNonexistentId_Returns404()
    {
        // Act
        var response = await _client.GetAsync("/api/v1/admin/cloud-rasters/99999");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/cloud-rasters/{id}")]
    public async Task DeleteCog_WithNonexistentId_Returns404()
    {
        // Act
        var response = await _client.DeleteAsync("/api/v1/admin/cloud-rasters/99999");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters/{id}/refresh")]
    public async Task RefreshCog_WithNonexistentId_Returns404()
    {
        // Act
        var response = await _client.PostAsync("/api/v1/admin/cloud-rasters/99999/refresh", null);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task CogCrud_RegisterListGetDelete_Lifecycle()
    {
        // Arrange — register a COG for the uniquely bound publication index 1.
        var request = new
        {
            layerId = 1,
            name = "lifecycle-test-cog",
            description = "Integration test COG",
            provider = "AwsS3",
            bucket = "test-bucket",
            objectKey = "lifecycle-test.tif"
        };

        // Act — Register
        var createResponse = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        using var createDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        var id = createDoc.RootElement.GetProperty("id").GetInt64();
        id.Should().BeGreaterThan(0);
        createDoc.RootElement.GetProperty("name").GetString().Should().Be("lifecycle-test-cog");
        createDoc.RootElement.GetProperty("provider").GetString().Should().Be("AwsS3");

        // Act — List by layer
        var listResponse = await _client.GetAsync("/api/v1/admin/cloud-rasters?layerId=1");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var listDoc = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync());
        listDoc.RootElement.GetArrayLength().Should().BeGreaterOrEqualTo(1);
        listDoc.RootElement.EnumerateArray()
            .Should().Contain(e => e.GetProperty("id").GetInt64() == id);

        // Act — Get by ID
        var getResponse = await _client.GetAsync($"/api/v1/admin/cloud-rasters/{id}");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        using var getDoc = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        getDoc.RootElement.GetProperty("id").GetInt64().Should().Be(id);
        getDoc.RootElement.GetProperty("objectKey").GetString().Should().Be("lifecycle-test.tif");

        // Act — Delete
        var deleteResponse = await _client.DeleteAsync($"/api/v1/admin/cloud-rasters/{id}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Act — Verify deleted
        var getAfterDelete = await _client.GetAsync($"/api/v1/admin/cloud-rasters/{id}");
        getAfterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_SameObjectDifferentLayers_Returns201ForEachLayer()
    {
        // Arrange — register a COG
        var request = new
        {
            layerId = 1,
            name = "duplicate-test-cog",
            provider = "AwsS3",
            bucket = "dup-test-bucket",
            objectKey = "duplicate-test.tif"
        };

        var firstResponse = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        // Act — register the same object for another layer
        var secondLayerRequest = new
        {
            layerId = 2,
            name = "duplicate-test-cog-2",
            provider = "AwsS3",
            bucket = "dup-test-bucket",
            objectKey = "duplicate-test.tif"
        };
        var secondResponse = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", secondLayerRequest);

        // Assert
        secondResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        // Cleanup
        using var firstDoc = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        var firstId = firstDoc.RootElement.GetProperty("id").GetInt64();
        await _client.DeleteAsync($"/api/v1/admin/cloud-rasters/{firstId}");

        using var secondDoc = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync());
        var secondId = secondDoc.RootElement.GetProperty("id").GetInt64();
        await _client.DeleteAsync($"/api/v1/admin/cloud-rasters/{secondId}");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/cloud-rasters")]
    public async Task RegisterCog_DuplicateObjectSameLayer_Returns409()
    {
        // Arrange — register a COG
        var request = new
        {
            layerId = 1,
            name = "duplicate-test-cog",
            provider = "AwsS3",
            bucket = "dup-test-bucket-same-layer",
            objectKey = "duplicate-test.tif"
        };

        var firstResponse = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", request);
        firstResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        // Act — attempt to register the same object for the same layer again
        var duplicateRequest = new
        {
            layerId = 1,
            name = "duplicate-test-cog-2",
            provider = "AwsS3",
            bucket = "dup-test-bucket-same-layer",
            objectKey = "duplicate-test.tif"
        };
        var secondResponse = await _client.PostAsJsonAsync("/api/v1/admin/cloud-rasters", duplicateRequest);

        // Assert — should return 409 Conflict, not 500
        secondResponse.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await secondResponse.Content.ReadAsStringAsync()).Should().Contain("already registered");

        // Cleanup
        using var doc = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetInt64();
        await _client.DeleteAsync($"/api/v1/admin/cloud-rasters/{id}");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.CogParser;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Honua.Server.Features.Protocols.Rasters.CogArtifacts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Export)]
public sealed class CogArtifactEndpointTests : IAsyncLifetime
{
    private const long PrimaryRasterId = 41;
    private static readonly byte[] CogBytes = BuildFakeCogBytes();

    private readonly WebAppFixture _fixture = new();
    private IRasterStore _rasterStore = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _rasterStore = Substitute.For<IRasterStore>();
        _rasterStore.GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>())
            .Returns(new RasterInfo
            {
                Id = PrimaryRasterId,
                LayerId = WebAppFixture.TestLayerId,
                Name = "primary",
                Width = 64,
                Height = 64,
                BandCount = 1,
                Srid = 4326,
                PixelType = "32BF",
            });
        _rasterStore.GetPrimaryRasterInfoAsync(Arg.Is<int>(id => id != WebAppFixture.TestLayerId), Arg.Any<CancellationToken>())
            .Returns((RasterInfo?)null);
        _rasterStore.ExportImageAsync(
                WebAppFixture.TestLayerId,
                PrimaryRasterId,
                Arg.Is<RasterQuery>(q => q.OutputFormat == RasterFormat.COG),
                Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = CogBytes,
                ContentType = "image/tiff",
                Width = 64,
                Height = 64,
                Srid = 4326,
                BandCount = 1,
            });

        _fixture.ReplaceService<IRasterStore>(_rasterStore);
        _fixture.WithTestAuthorization();
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    [Endpoint("HEAD /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_ConditionalReads_HonorValidatorsBeforeRanges()
    {
        var descriptor = await PublishAsync();
        var url = descriptor.GetProperty("url").GetString()!;
        await ArtifactHttpAssertions.AssertConditionalReadsAsync(_client, url);
        await ArtifactHttpAssertions.AssertIgnoredRangeServesWholeLargeArtifactAsync(
            _client, url, _fixture.GetOptionalService<ICloudFileStorage>()!,
            descriptor.GetProperty("artifactId").GetString()!);
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    [Endpoint("HEAD /api/v1/rasters/cog/{*artifactId}")]
    [InlineData(ReadRestriction.RowFilter)]
    [InlineData(ReadRestriction.FieldMask)]
    public async Task CogProxy_CallerReadPolicyRestrictsLayer_RefusesArtifactBytes(ReadRestriction restriction)
    {
        var url = (await PublishAsync()).GetProperty("url").GetString()!;
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var resource = snapshot.ResolveResource(CogPublicationBinding.Resolve(snapshot, WebAppFixture.TestLayerId)!)!;

        await using (await CallerReadPolicy.RestrictAsync(_fixture.Services, resource.Metadata.Name, restriction))
        {
            foreach (var request in ArtifactHttpAssertions.RestrictedReadRequests(url, rangeEnd: 15))
            {
                using var sent = request;
                using var response = await _client.SendAsync(sent);
                response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
                response.Content.Headers.ContentRange.Should().BeNull();
                (await response.Content.ReadAsByteArrayAsync()).Should().NotContainInOrder(CogBytes.Take(16));
            }
        }

        using var unrestrictedRequest = new HttpRequestMessage(HttpMethod.Get, url);
        unrestrictedRequest.Headers.Range = new RangeHeaderValue(0, 15);
        using var unrestricted = await _client.SendAsync(unrestrictedRequest);
        unrestricted.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await unrestricted.Content.ReadAsByteArrayAsync()).Should().Equal(CogBytes.Take(16));
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/raster-artifacts/cog")]
    public async Task PublishCog_Republish_PreservesLogicalArtifactIdAndUrl()
    {
        var original = await PublishAsync();
        var replacement = await PublishAsync();
        replacement.GetProperty("artifactId").GetString().Should().Be(original.GetProperty("artifactId").GetString());
        replacement.GetProperty("url").GetString().Should().Be(original.GetProperty("url").GetString());
        replacement.GetProperty("url").GetString().Should().NotContain(".honua-");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/raster-artifacts/cog")]
    public async Task PublishCog_ExportsThePrimaryRasterUnderADeterministicKey()
    {
        var descriptor = await PublishAsync();

        descriptor.GetProperty("artifactId").GetString().Should().Be($"cog/{WebAppFixture.TestLayerId}/{PrimaryRasterId}.tif");
        descriptor.GetProperty("url").GetString().Should().Be($"/api/v1/rasters/cog/cog/{WebAppFixture.TestLayerId}/{PrimaryRasterId}.tif");
        descriptor.GetProperty("sizeBytes").GetInt64().Should().Be(CogBytes.LongLength);
        descriptor.GetProperty("contentType").GetString().Should().Be("image/tiff; application=geotiff; profile=cloud-optimized");
        descriptor.GetProperty("width").GetInt32().Should().Be(64);
        descriptor.GetProperty("height").GetInt32().Should().Be(64);
        descriptor.GetProperty("srid").GetInt32().Should().Be(4326);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_ResolvesS3LowercasedUserMetadataKeys()
    {
        var descriptor = await PublishAsync();
        var artifactId = descriptor.GetProperty("artifactId").GetString()!;
        var stored = await _fixture.GetOptionalService<ICloudFileStorage>()!
            .GetMetadataAsync(artifactId);
        stored.Should().NotBeNull();

        var s3Metadata = stored! with
        {
            Metadata = stored.Metadata.ToImmutableDictionary(
                pair => pair.Key.ToLowerInvariant(),
                pair => pair.Value,
                StringComparer.Ordinal),
        };
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync(artifactId, Arg.Any<CancellationToken>())
            .Returns(s3Metadata);
        var graphProvider = new TestMetadataV2GraphProvider(_fixture.GetCurrentV2GraphSnapshot().Graph);
        var services = new ServiceCollection()
            .AddSingleton(_rasterStore)
            .AddSingleton(storage)
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<CogArtifactService>>(NullLogger<CogArtifactService>.Instance)
            .BuildServiceProvider();
        var service = new CogArtifactService(services);

        var resolved = await service.ResolvePublishedAsync(artifactId, CancellationToken.None);
        resolved.Should().NotBeNull();
        resolved!.File.FileId.Should().Be(artifactId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/raster-artifacts/cog")]
    public async Task PublishCog_UnknownLayer_Returns404()
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/admin/raster-artifacts/cog", new { layerId = 987654 });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/raster-artifacts/cog")]
    public async Task PublishCog_ServiceIndexDiffersFromStorageLayer_ExportsOnlyBoundRaster()
    {
        const int storageLayerId = 2701;
        const long boundRasterId = 42;
        var boundBytes = CogBytes.ToArray();
        boundBytes[16] ^= 0xFF;
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var publication = ImagePublication(graph);
        var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == publication.ResourceId);
        var bindingId = publication.StorageBindingId ?? resource.PrimaryStorageBindingId;
        SetGraph(graph with
        {
            StorageBindings = graph.StorageBindings.Select(binding => binding.Metadata.Id == bindingId
                ? binding with { StorageLayerId = storageLayerId } : binding).ToArray()
        });
        _rasterStore.GetPrimaryRasterInfoAsync(storageLayerId, Arg.Any<CancellationToken>())
            .Returns(new RasterInfo
            {
                Id = boundRasterId,
                LayerId = storageLayerId,
                Name = "bound primary",
                Width = 64,
                Height = 64,
                BandCount = 1,
                Srid = 4326,
                PixelType = "32BF",
            });
        _rasterStore.ExportImageAsync(storageLayerId, boundRasterId,
                Arg.Is<RasterQuery>(query => query.OutputFormat == RasterFormat.COG),
                Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = boundBytes,
                ContentType = "image/tiff",
                Width = 64,
                Height = 64,
                Srid = 4326,
                BandCount = 1,
            });

        var descriptor = await PublishAsync(storageLayerId);

        descriptor.GetProperty("artifactId").GetString()
            .Should().Be($"cog/{storageLayerId}/{boundRasterId}.tif");
        await _rasterStore.Received(1).GetPrimaryRasterInfoAsync(storageLayerId, Arg.Any<CancellationToken>());
        await _rasterStore.Received(1).ExportImageAsync(storageLayerId, boundRasterId,
            Arg.Is<RasterQuery>(query => query.OutputFormat == RasterFormat.COG), Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceive().GetPrimaryRasterInfoAsync(WebAppFixture.TestLayerId, Arg.Any<CancellationToken>());
        await _rasterStore.DidNotReceive().ExportImageAsync(WebAppFixture.TestLayerId,
            Arg.Any<long>(), Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>());

        using var response = await _client.GetAsync(descriptor.GetProperty("url").GetString()!);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(boundBytes);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/raster-artifacts/cog")]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task PublishCog_TwoServicesAtLayerIndexZero_ResolvesBothByStorageLayerIdAndFailsClosedOnZero()
    {
        const int storageA = 2801;
        const int storageB = 2802;
        var bytesA = CogBytes.ToArray();
        bytesA[16] ^= 0xAA;
        var bytesB = CogBytes.ToArray();
        bytesB[16] ^= 0x55;
        SetGraph(BuildTwoServiceLayerZeroGraph(_fixture.GetCurrentV2GraphSnapshot().Graph.Revision, storageA, storageB));
        ConfigureStubRaster(storageA, 101, bytesA);
        ConfigureStubRaster(storageB, 102, bytesB);

        var descriptorA = await PublishAsync(storageA);
        var descriptorB = await PublishAsync(storageB);
        descriptorA.GetProperty("artifactId").GetString().Should().Be($"cog/{storageA}/101.tif");
        descriptorB.GetProperty("artifactId").GetString().Should().Be($"cog/{storageB}/102.tif");

        using var ambiguous = await _client.PostAsJsonAsync("/api/v1/admin/raster-artifacts/cog", new { layerId = 0 });
        ambiguous.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var readA = await _client.GetAsync(descriptorA.GetProperty("url").GetString()!);
        readA.StatusCode.Should().Be(HttpStatusCode.OK);
        (await readA.Content.ReadAsByteArrayAsync()).Should().Equal(bytesA);

        using var readB = await _client.GetAsync(descriptorB.GetProperty("url").GetString()!);
        readB.StatusCode.Should().Be(HttpStatusCode.OK);
        (await readB.Content.ReadAsByteArrayAsync()).Should().Equal(bytesB);
    }

    private static MetadataV2Graph BuildTwoServiceLayerZeroGraph(long revision, int storageA, int storageB)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var allowAnon = new AccessPolicy { AllowAnonymous = true };
        return new MetadataV2Graph
        {
            Revision = revision,
            Services =
            [
                new MetadataV2Service { Metadata = new() { Id = "svc-cog-a", Name = "svc-cog-a" }, Protocols = [ServiceProtocols.ImageServer], AccessPolicy = allowAnon, Status = active },
                new MetadataV2Service { Metadata = new() { Id = "svc-cog-b", Name = "svc-cog-b" }, Protocols = [ServiceProtocols.ImageServer], AccessPolicy = allowAnon, Status = active },
            ],
            Resources =
            [
                new MetadataV2Object { Metadata = new() { Id = "res-cog-a", Name = "cog_a" }, Type = MetadataV2ObjectType.RasterDataset, AccessPolicy = allowAnon, Status = active, StorageBindingIds = ["bind-cog-a"], PrimaryStorageBindingId = "bind-cog-a" },
                new MetadataV2Object { Metadata = new() { Id = "res-cog-b", Name = "cog_b" }, Type = MetadataV2ObjectType.RasterDataset, AccessPolicy = allowAnon, Status = active, StorageBindingIds = ["bind-cog-b"], PrimaryStorageBindingId = "bind-cog-b" },
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding { Metadata = new() { Id = "bind-cog-a", Name = "bind-cog-a" }, ObjectId = "res-cog-a", StorageType = MetadataV2StorageType.RelationalTable, Locator = "cog.a", StorageLayerId = storageA, Status = active },
                new MetadataV2StorageBinding { Metadata = new() { Id = "bind-cog-b", Name = "bind-cog-b" }, ObjectId = "res-cog-b", StorageType = MetadataV2StorageType.RelationalTable, Locator = "cog.b", StorageLayerId = storageB, Status = active },
            ],
            Publications =
            [
                new MetadataV2Layer { Metadata = new() { Id = "pub-cog-a", Name = "0" }, ServiceId = "svc-cog-a", ObjectId = "res-cog-a", StorageBindingId = "bind-cog-a", LayerTypeValue = MetadataV2LayerType.EsriImageLayer, LayerIndex = 0, IsPrimary = true, Status = active },
                new MetadataV2Layer { Metadata = new() { Id = "pub-cog-b", Name = "0" }, ServiceId = "svc-cog-b", ObjectId = "res-cog-b", StorageBindingId = "bind-cog-b", LayerTypeValue = MetadataV2LayerType.EsriImageLayer, LayerIndex = 0, IsPrimary = true, Status = active },
            ],
        };
    }

    private void ConfigureStubRaster(int storageLayerId, long rasterId, byte[] bytes)
    {
        _rasterStore.GetPrimaryRasterInfoAsync(storageLayerId, Arg.Any<CancellationToken>())
            .Returns(new RasterInfo { Id = rasterId, LayerId = storageLayerId, Name = $"raster-{storageLayerId}", Width = 64, Height = 64, BandCount = 1, Srid = 4326, PixelType = "32BF" });
        _rasterStore.ExportImageAsync(storageLayerId, rasterId, Arg.Is<RasterQuery>(q => q.OutputFormat == RasterFormat.COG), Arg.Any<CancellationToken>())
            .Returns(new RasterResult { Data = bytes, ContentType = "image/tiff", Width = 64, Height = 64, Srid = 4326, BandCount = 1 });
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_FullGet_ServesTheExportedBytesVerbatim()
    {
        var descriptor = await PublishAsync();
        var url = descriptor.GetProperty("url").GetString()!;

        using var response = await _client.GetAsync(url);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.ToString().Should().Be("image/tiff; application=geotiff; profile=cloud-optimized");
        response.Headers.AcceptRanges.Should().Contain("bytes");
        var body = await response.Content.ReadAsByteArrayAsync();
        body.Should().Equal(CogBytes);
    }

    [IntegrationTest]
    [Endpoint("HEAD /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_Head_ReportsTheArtifactLengthOnEveryProbe()
    {
        var descriptor = await PublishAsync();
        var url = descriptor.GetProperty("url").GetString()!;

        // GDAL /vsicurl probes HEAD before each open; output length must remain stable.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            request.Headers.AcceptEncoding.ParseAdd("gzip, deflate, br");
            using var response = await _client.SendAsync(request);

            response.StatusCode.Should().Be(HttpStatusCode.OK, $"HEAD attempt {attempt}");
            response.Headers.AcceptRanges.Should().Contain("bytes");
            response.Content.Headers.ContentLength.Should().Be(CogBytes.LongLength, $"HEAD attempt {attempt}");
            (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_RangeRequest_Returns206WithExactlyThoseBytes()
    {
        var descriptor = await PublishAsync();
        var url = descriptor.GetProperty("url").GetString()!;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(16, 47);
        using var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Content.Headers.ContentRange!.ToString().Should().Be($"bytes 16-47/{CogBytes.Length}");
        var body = await response.Content.ReadAsByteArrayAsync();
        body.Should().Equal(CogBytes.AsSpan(16, 32).ToArray());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_RangeAfterAWarmFullGet_IsNotServedFromTheOutputCache()
    {
        var descriptor = await PublishAsync();
        var url = descriptor.GetProperty("url").GetString()!;

        // GDAL opens a COG with a full or large first read and then ranges into it. A
        // cached whole-body 200 must never answer the ranged GET that follows.
        using (var warm = await _client.GetAsync(url))
        {
            warm.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 3);
        using var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Headers.Contains("Age").Should().BeFalse("a ranged GET must bypass the output cache");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(CogBytes.AsSpan(0, 4).ToArray());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_UnknownArtifact_Returns404()
    {
        using var response = await _client.GetAsync($"/api/v1/rasters/cog/cog/{WebAppFixture.TestLayerId}/{Guid.NewGuid():N}.tif");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [InlineData("GET", false, false)]
    [InlineData("HEAD", false, false)]
    [InlineData("GET", true, false)]
    [InlineData("GET", false, true)]
    [InlineData("HEAD", false, true)]
    [InlineData("GET", true, true)]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    [Endpoint("HEAD /api/v1/rasters/cog/{*artifactId}")]
    [Operation(Operations.Security)]
    [SecurityTest]
    public async Task CogProxy_SourceBecomesRestricted_AnonymousReadIsUnauthorizedBeforeBytesOrHeaders(
        string method, bool range, bool restrictService)
    {
        var descriptor = await PublishAsync();
        var url = descriptor.GetProperty("url").GetString()!;
        var initial = _fixture.GetCurrentV2GraphSnapshot();
        var publication = ImagePublication(initial.Graph);
        var publicPolicy = new AccessPolicy { AllowAnonymous = true };
        SetGraph(initial.Graph with
        {
            Resources = initial.Graph.Resources.Select(resource => resource.Metadata.Id == publication.ResourceId
                ? resource with { AccessPolicy = publicPolicy } : resource).ToArray(),
            Services = initial.Graph.Services.Select(service => service.Metadata.Id == publication.ServiceId
                ? service with { AccessPolicy = publicPolicy } : service).ToArray()
        });

        using var anonymous = _fixture.CreateClient();
        using (var warm = await anonymous.GetAsync(url))
        {
            warm.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var policy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["admin"] };
        SetGraph(snapshot.Graph with
        {
            Resources = snapshot.Graph.Resources.Select(resource => !restrictService && resource.Metadata.Id == publication.ResourceId
                ? resource with { AccessPolicy = policy } : resource).ToArray(),
            Services = snapshot.Graph.Services.Select(service => restrictService && service.Metadata.Id == publication.ServiceId
                ? service with { AccessPolicy = policy } : service).ToArray()
        });

        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (range)
        {
            request.Headers.Range = new RangeHeaderValue(0, 3);
        }
        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var response = await anonymous.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.ETag.Should().BeNull();
        response.Headers.AcceptRanges.Should().NotContain("bytes",
            "a denied response must not advertise the COG artifact's byte ranges");
        response.Content.Headers.ContentRange.Should().BeNull();
        if (request.Method == HttpMethod.Get)
        {
            var denial = await response.Content.ReadFromJsonAsync<JsonElement>();
            denial.GetProperty("status").GetInt32().Should().Be(401);
            denial.GetProperty("detail").GetString().Should().Be("Authentication is required to access this resource.");
        }

        using var authorized = _fixture.CreateAdminClient();
        using var allowed = await authorized.GetAsync(url);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await allowed.Content.ReadAsByteArrayAsync()).Should().Equal(CogBytes);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/raster-artifacts/cog")]
    public async Task PublishCog_AmbiguousImagePublications_Returns404()
    {
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var publication = ImagePublication(graph);
        SetGraph(graph with
        {
            Publications = [.. graph.Publications, publication with
            {
                Metadata = publication.Metadata with { Id = "ambiguous-image-publication" }
            }]
        });

        using var response = await _client.PostAsJsonAsync("/api/v1/admin/raster-artifacts/cog",
            new { layerId = WebAppFixture.TestLayerId });
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_PublicationRebound_DoesNotServePreviousResourceBytes()
    {
        var descriptor = await PublishAsync();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var publication = ImagePublication(graph);
        var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == publication.ResourceId);
        var replacement = resource with { Metadata = resource.Metadata with { Id = "replacement-cog-resource" } };
        SetGraph(graph with
        {
            Resources = [.. graph.Resources, replacement],
            Publications = graph.Publications.Select(candidate => candidate.Metadata.Id == publication.Metadata.Id
                ? candidate with { ResourceId = replacement.Metadata.Id } : candidate).ToArray()
        });

        using var response = await _client.GetAsync(descriptor.GetProperty("url").GetString()!);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/rasters/cog/{*artifactId}")]
    public async Task CogProxy_StorageBindingReboundUnderSameId_DoesNotServePreviousBytes()
    {
        var descriptor = await PublishAsync();
        var graph = _fixture.GetCurrentV2GraphSnapshot().Graph;
        var publication = ImagePublication(graph);
        var resource = graph.Resources.Single(candidate => candidate.Metadata.Id == publication.ResourceId);
        var bindingId = publication.StorageBindingId ?? resource.PrimaryStorageBindingId;
        var binding = graph.StorageBindings.Single(candidate => candidate.Metadata.Id == bindingId);
        SetGraph(graph with
        {
            StorageBindings = graph.StorageBindings.Select(candidate => candidate.Metadata.Id == bindingId
                ? candidate with { Locator = binding.Locator + "_rebound" } : candidate).ToArray()
        });

        using var response = await _client.GetAsync(descriptor.GetProperty("url").GetString()!);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static MetadataV2Layer ImagePublication(MetadataV2Graph graph)
        => graph.Publications.Single(publication => publication.LayerIndex == WebAppFixture.TestLayerId &&
            publication.PublicationType == MetadataV2LayerType.EsriImageLayer);

    private void SetGraph(MetadataV2Graph graph)
        => _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { Revision = graph.Revision + 1 }, schema: _fixture.MetadataGraphSchema);

    private async Task<JsonElement> PublishAsync(int? layerId = null)
    {
        using var response = await _client.PostAsJsonAsync("/api/v1/admin/raster-artifacts/cog", new { layerId = layerId ?? WebAppFixture.TestLayerId });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static byte[] BuildFakeCogBytes()
    {
        var bytes = new byte[4096];
        bytes[0] = (byte)'I';
        bytes[1] = (byte)'I';
        bytes[2] = 42;
        bytes[3] = 0;
        for (var i = 4; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 31 + 7) & 0xFF);
        }

        return bytes;
    }
}

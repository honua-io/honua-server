// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Honua.CloudIntegration.Tests;

// The real storage and range-reader clients behind the scene routes, with scenes registered in PostgreSQL.
[Trait(CloudIntegrationTraits.Category, CloudIntegrationTraits.CloudIntegration)]
[Trait("Category", "Integration")]
[Trait("Category", "Emulator")]
[Trait("Tier", "Slow")]
[SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "xUnit calls IAsyncLifetime.DisposeAsync, which disposes the client.")]
public sealed class SceneObjectOriginLocalStackTests(LocalStackFixture localStack) : IClassFixture<LocalStackFixture>, IAsyncLifetime
{
    private const string SceneId = "harbour";
    private const string Tile = "tiles/deep/0.b3dm";
    private static readonly byte[] TileBytes = [.. Enumerable.Range(0, 250).Select(i => (byte)i)];

    private readonly string _bucket = "honua-scene-" + Guid.NewGuid().ToString("N");
    private readonly string _assetRoot = Path.Join(Path.GetTempPath(), $"honua-scene-origin-{Guid.NewGuid():N}");
    private AmazonS3Client? _s3;
    private WebAppFixture? _server;

    public async Task InitializeAsync()
    {
        if (!localStack.Available)
        {
            return;
        }

        _s3 = new AmazonS3Client(
            LocalStackFixture.AccessKeyId,
            LocalStackFixture.SecretAccessKey,
            new AmazonS3Config
            {
                ServiceURL = localStack.ServiceUrl,
                ForcePathStyle = true,
                AuthenticationRegion = LocalStackFixture.Region
            });
        await _s3.PutBucketAsync(_bucket);
        await PutAsync("rev-1/tileset.json", Encoding.UTF8.GetBytes("""{"asset":{"version":"1.1"}}"""));
        await PutAsync($"rev-1/{Tile}", TileBytes);
        await PutAsync("rev-1/.honua-manifest", Encoding.UTF8.GetBytes($"tileset.json\n{Tile}\n"));

        _server = new WebAppFixture().ConfigureWebHost(builder => builder
            .UseSetting("FileStorage:Provider", "AwsS3")
            .UseSetting("FileStorage:AwsS3:BucketName", _bucket)
            .UseSetting("FileStorage:AwsS3:Region", LocalStackFixture.Region)
            .UseSetting("FileStorage:AwsS3:ServiceUrl", localStack.ServiceUrl)
            .UseSetting("FileStorage:AwsS3:ForcePathStyle", "true")
            .UseSetting("FileStorage:AwsS3:AccessKeyId", LocalStackFixture.AccessKeyId)
            .UseSetting("FileStorage:AwsS3:SecretAccessKey", LocalStackFixture.SecretAccessKey))
            .ConfigureServices(static services => services
                .AddSingleton<ILicenseStatusProvider>(new TestLicenseEntitlementService(HonuaEdition.Pro)));
        await _server.InitializeAsync();
        await RegisterAsync();
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        _s3?.Dispose();
        if (Directory.Exists(_assetRoot))
        {
            Directory.Delete(_assetRoot, recursive: true);
        }
    }

    [SkippableFact]
    public async Task SceneRoutes_PublishedScene_ServeRootNestedRangeHeadAndConditionalReads()
    {
        Skip.IfNot(localStack.Available, "LocalStack Community not available (Docker daemon absent).");

        using var root = await GetAsync("tileset.json");
        using var nested = await GetAsync(Tile);
        using var range = await GetAsync(Tile, ("Range", "bytes=100-149"));
        using var unsatisfiable = await GetAsync(Tile, ("Range", "bytes=250-"));
        using var unchanged = await GetAsync(Tile, ("If-None-Match", nested.Headers.ETag!.ToString()));
        using var head = await _server!.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/scenes/{SceneId}/{Tile}"));

        root.StatusCode.Should().Be(HttpStatusCode.OK);
        nested.StatusCode.Should().Be(HttpStatusCode.OK);
        (await nested.Content.ReadAsByteArrayAsync()).Should().Equal(TileBytes);
        range.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        range.Content.Headers.ContentRange!.ToString().Should().Be("bytes 100-149/250");
        (await range.Content.ReadAsByteArrayAsync()).Should().Equal(TileBytes[100..150]);
        unsatisfiable.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        unchanged.StatusCode.Should().Be(HttpStatusCode.NotModified);
        head.Content.Headers.ContentLength.Should().Be(TileBytes.Length);
        Directory.Exists(_assetRoot).Should().BeFalse("serving a tile must not download the scene");
    }

    [SkippableFact]
    public async Task GetOpenUsdStage_FreshReplica_StreamsFromObjectStorageWithoutHydratingAssetRoot()
    {
        Skip.IfNot(localStack.Available, "LocalStack Community not available (Docker daemon absent).");

        using var stage = await GetAsync("exports/openusd/stage.usda");

        stage.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await stage.Content.ReadAsStringAsync();
        body.Should().Contain("#usda 1.0").And.Contain($"/scenes/{SceneId}/tileset.json");
        Directory.Exists(_assetRoot).Should().BeFalse("reading the OpenUSD manifest streams tileset.json from object storage without downloading scene tiles");
    }

    [SkippableFact]
    public async Task SceneRoutes_SceneReplaced_ServeTheNewRevision()
    {
        Skip.IfNot(localStack.Available, "LocalStack Community not available (Docker daemon absent).");
        using var before = await GetAsync(Tile, ("Range", "bytes=0-3"));
        await PutAsync($"rev-2/{Tile}", [9, 8, 7, 6]);
        await UpdatePrefixAsync("rev-2");

        using var after = await GetAsync(Tile, ("Range", "bytes=0-3"));

        before.Headers.ETag.Should().NotBe(after.Headers.ETag);
        (await after.Content.ReadAsByteArrayAsync()).Should().Equal(9, 8, 7, 6);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenReadAsync_ObjectOverwrittenAfterItsMetadata_ReportsRevisionChanged(bool ranged)
    {
        Skip.IfNot(localStack.Available, "LocalStack Community not available (Docker daemon absent).");
        var reader = _server!.Services.GetRequiredService<ISceneObjectOriginReader>();
        var scene = await FindSceneAsync();
        var metadata = await reader.GetMetadataAsync(scene, Tile);
        await PutAsync($"rev-1/{Tile}", [1, 2, 3, 4]);

        await using var read = await reader.OpenReadAsync(scene, metadata!, ranged ? new SceneByteRange(0, 4) : null);

        read.Status.Should().Be(SceneObjectAssetReadStatus.RevisionChanged);
    }

    private Task<PutObjectResponse> PutAsync(string key, byte[] bytes)
        => _s3!.PutObjectAsync(new PutObjectRequest { BucketName = _bucket, Key = $"scenes/{key}", InputStream = new MemoryStream(bytes) });

    private async Task<HttpResponseMessage> GetAsync(string path, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/scenes/{SceneId}/{path}");
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value).Should().BeTrue();
        }

        return await _server!.Client.SendAsync(request);
    }

    private async Task RegisterAsync()
    {
        _server!.Services.GetRequiredService<ICloudFileStorage>().Provider.Should().Be(CloudStorageProvider.AwsS3);
        await using var scope = _server.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>().RegisterAsync(new SceneDatasetRecord
        {
            DatasetId = Guid.NewGuid(),
            Id = SceneId,
            Name = SceneId,
            AssetRoot = _assetRoot,
            AssetStoragePrefix = "scenes/rev-1",
            TilesetFileName = "tileset.json",
            DatasetType = SceneDatasetType.HostedTiles,
            CachePolicy = SceneCachePolicy.Default,
            IsPublic = true,
            Status = SceneDatasetStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = "test"
        });
    }

    private async Task UpdatePrefixAsync(string revision)
    {
        await using var scope = _server!.Services.CreateAsyncScope();
        var registration = scope.ServiceProvider.GetRequiredService<ISceneRegistrationService>();
        var record = await registration.GetBySceneIdAsync(SceneId);
        await registration.UpdateAsync(record! with { AssetStoragePrefix = $"scenes/{revision}" });
    }

    private async Task<SceneDataset> FindSceneAsync()
    {
        await using var scope = _server!.Services.CreateAsyncScope();
        var scene = await scope.ServiceProvider.GetRequiredService<ISceneDatasetRegistry>().FindAsync(SceneId);
        scene.Should().NotBeNull();
        return scene!;
    }
}

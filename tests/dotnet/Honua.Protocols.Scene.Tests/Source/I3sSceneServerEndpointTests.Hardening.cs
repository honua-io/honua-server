// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Scene;

public sealed partial class I3sSceneServerEndpointTests
{
    private const string InvertedVerticalTilesetJson = """
        {
          "asset": { "version": "1.1" },
          "geometricError": 100,
          "root": {
            "boundingVolume": { "region": [-1.3, 0.7, -1.29, 0.71, 50.0, 10.0] },
            "geometricError": 0
          }
        }
        """;

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodepages/{pageId:int}")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/statistics/{fieldKey}/0")]
    public async Task MetadataEndpoints_ProtectedScene_WithAuth_ReturnPrivateNoStoreAndCredentialVary()
    {
        string[] paths =
        [
            $"/scenes/{ProtectedSceneId}/SceneServer",
            $"/scenes/{ProtectedSceneId}/SceneServer/layers/0",
            $"/scenes/{ProtectedSceneId}/SceneServer/layers/0/nodepages/0",
            $"/scenes/{ProtectedSceneId}/SceneServer/layers/0/statistics/f_0/0",
        ];

        foreach (var path in paths)
        {
            using var response = await _authenticatedClient.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, path);
            response.Headers.CacheControl?.Private.Should().BeTrue(path);
            response.Headers.CacheControl?.NoStore.Should().BeTrue(path);
            response.Headers.Vary.Should().Contain("Authorization", path);
            response.Headers.Vary.Should().Contain("X-API-Key", path);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    public async Task GetLayer_TilesetWithInvertedVerticalRange_OmitsZBounds()
    {
        var tempDir = Path.Join(Path.GetTempPath(), "i3s-inverted-z-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var sceneId = "i3s-inverted-z-" + Guid.NewGuid().ToString("N")[..8];
        var registration = _enterpriseFixture.GetService<ISceneRegistrationService>();
        SceneDatasetRecord? registered = null;
        try
        {
            registered = await RegisterTemporaryTilesetAsync(registration, TemporaryScene(sceneId, tempDir));

            using var response = await _enterpriseFixture.Client.GetAsync($"/scenes/{sceneId}/SceneServer/layers/0");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var fullExtent = json.RootElement.GetProperty("fullExtent");
            fullExtent.TryGetProperty("zmin", out _).Should().BeFalse();
            fullExtent.TryGetProperty("zmax", out _).Should().BeFalse();
        }
        finally
        {
            await CleanupTemporaryTilesetAsync(registration, registered, tempDir);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodepages/{pageId:int}")]
    public async Task GetLayer_TilesetOverTheSizeLimits_KeepsStoredHeightsAndNamesTheNodePageLimit()
    {
        var tempDir = Path.Join(Path.GetTempPath(), "i3s-large-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var sceneId = "i3s-large-" + Guid.NewGuid().ToString("N")[..8];
        var registration = _enterpriseFixture.GetService<ISceneRegistrationService>();
        SceneDatasetRecord? registered = null;
        try
        {
            var scene = TemporaryScene(sceneId, tempDir);
            registered = await RegisterTemporaryTilesetAsync(
                registration, scene with { Extent = scene.Extent! with { ZMin = 5, ZMax = 80 } });
            using (var tileset = File.OpenWrite(Path.Join(tempDir, "tileset.json")))
            {
                tileset.SetLength(TilesetVerticalRange.MaxFileBytes + 1);
            }

            using var layer = JsonDocument.Parse(await _enterpriseFixture.Client.GetStringAsync($"/scenes/{sceneId}/SceneServer/layers/0"));
            using var nodePage = await _enterpriseFixture.Client.GetAsync($"/scenes/{sceneId}/SceneServer/layers/0/nodepages/0");

            var fullExtent = layer.RootElement.GetProperty("fullExtent");
            fullExtent.GetProperty("zmin").GetDouble().Should().Be(5);
            fullExtent.GetProperty("zmax").GetDouble().Should().Be(80);
            nodePage.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await nodePage.Content.ReadAsStringAsync()).Should().Contain("at most 32 MiB");
        }
        finally
        {
            await CleanupTemporaryTilesetAsync(registration, registered, tempDir);
        }
    }

    private static async Task<SceneDatasetRecord> RegisterTemporaryTilesetAsync(
        ISceneRegistrationService registration,
        SceneDatasetRecord scene)
    {
        await File.WriteAllTextAsync(Path.Join(scene.AssetRoot, scene.TilesetFileName), InvertedVerticalTilesetJson);
        return await registration.RegisterAsync(scene);
    }

    private static SceneDatasetRecord TemporaryScene(string sceneId, string tempDir)
        => new()
        {
            DatasetId = Guid.NewGuid(),
            Id = sceneId,
            Name = sceneId,
            AssetRoot = tempDir,
            TilesetFileName = "tileset.json",
            DatasetType = SceneDatasetType.HostedTiles,
            Extent = new SceneExtent(-74.5, 40.1, -73.9, 40.7),
            CachePolicy = SceneCachePolicy.Default,
            IsPublic = true,
            Status = SceneDatasetStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = "test",
        };

    private static async Task CleanupTemporaryTilesetAsync(
        ISceneRegistrationService registration,
        SceneDatasetRecord? registered,
        string tempDir)
    {
        if (registered is not null)
        {
            await registration.DeactivateAsync(registered.DatasetId);
        }
        if (Directory.Exists(tempDir))
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}

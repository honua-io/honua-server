// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Protocols.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Scene;

[Protocol(TestProtocols.Scene)]
public sealed class SceneOpenUsdManifestReaderTests
{
    [UnitTest]
    public async Task ReadAsync_ObservationSidecarWithSpaces_EmitsEscapedManifestUrls()
    {
        var root = CreateTempSceneRoot(
            """
            {
              "asset": { "version": "1.1" },
              "extras": {
                "bounds": { "west": -1, "south": 1, "east": 2, "north": 3 },
                "observationsLayer": { "sidecarUri": "project data/observations data.json" }
              }
            }
            """,
            ("project data/observations data.json", """
            {
              "schemaVersion": "1.0",
              "observations": []
            }
            """));

        try
        {
            var input = await OpenUsdSceneManifestReader.ReadAsync(
                CreateDataset(root),
                record: null,
                manifestUrl: "https://example.test/scenes/scene-1/exports/openusd/stage.usda",
                tilesetUrl: "https://example.test/scenes/scene-1/tileset.json",
                accessEnvelopeUrl: null,
                CancellationToken.None);

            var expectedUrl = "https://example.test/scenes/scene-1/project%20data/observations%20data.json";
            input.ObservationsUrl.Should().Be(expectedUrl);
            input.Observations!.SidecarUrl.Should().Be(expectedUrl);

            var manifest = OpenUsdSceneManifestWriter.Write(input);
            manifest.Content.Should().Contain($"\"honua:observationsUrl\" = \"{expectedUrl}\"");
            manifest.Content.Should().Contain($"\"honua:sidecarUrl\" = \"{expectedUrl}\"");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnitTest]
    public async Task ReadAsync_WithMalformedTilesetJson_ReturnsStableValidationMessage()
    {
        var root = CreateTempSceneRoot("{");

        try
        {
            var exception = await Assert.ThrowsAsync<OpenUsdManifestValidationException>(() =>
                OpenUsdSceneManifestReader.ReadAsync(
                    CreateDataset(root),
                    record: null,
                    manifestUrl: "https://example.test/scenes/scene-1/exports/openusd/stage.usda",
                    tilesetUrl: "https://example.test/scenes/scene-1/tileset.json",
                    accessEnvelopeUrl: null,
                    CancellationToken.None));

            exception.Reason.Should().Be("tileset_json_invalid");
            exception.Message.Should().Be("Scene tileset.json could not be parsed.");
            exception.InnerException.Should().BeOfType<System.Text.Json.JsonException>();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnitTest]
    public async Task ReadAsync_WithMalformedObservationSidecar_ReturnsStableValidationMessage()
    {
        var root = CreateTempSceneRoot(
            """
            {
              "asset": { "version": "1.1" },
              "extras": {
                "bounds": { "west": -1, "south": 1, "east": 2, "north": 3 },
                "observationsLayer": { "sidecarUri": "observations.json" }
              }
            }
            """,
            ("observations.json", "{"));

        try
        {
            var exception = await Assert.ThrowsAsync<OpenUsdManifestValidationException>(() =>
                OpenUsdSceneManifestReader.ReadAsync(
                    CreateDataset(root),
                    record: null,
                    manifestUrl: "https://example.test/scenes/scene-1/exports/openusd/stage.usda",
                    tilesetUrl: "https://example.test/scenes/scene-1/tileset.json",
                    accessEnvelopeUrl: null,
                    CancellationToken.None));

            exception.Reason.Should().Be("observations_sidecar_invalid");
            exception.Message.Should().Be("Observation sidecar could not be parsed.");
            exception.InnerException.Should().BeOfType<System.Text.Json.JsonException>();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData("EPSG:3857")]
    [InlineData("http://www.opengis.net/def/crs/EPSG/0/3857")]
    [Trait("Category", "Unit")]
    public async Task ReadAsync_WithProjectedSceneCrs_RejectsManifest(string crs)
    {
        var root = CreateTempSceneRoot(
            """
            {
              "asset": { "version": "1.1" },
              "extras": {
                "bounds": { "west": -1, "south": 1, "east": 2, "north": 3 }
              }
            }
            """);

        try
        {
            var exception = await Assert.ThrowsAsync<OpenUsdManifestValidationException>(() =>
                OpenUsdSceneManifestReader.ReadAsync(
                    CreateDataset(root),
                    new OpenUsdSceneManifestReader.SceneDatasetRecordView(Extent: null, Crs: crs),
                    manifestUrl: "https://example.test/scenes/scene-1/exports/openusd/stage.usda",
                    tilesetUrl: "https://example.test/scenes/scene-1/tileset.json",
                    accessEnvelopeUrl: null,
                    CancellationToken.None));

            exception.Reason.Should().Be("scene_crs_unsupported");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnitTest]
    public async Task ReadAsync_RecordExtentWithVerticalBounds_PreservesZMinAndZMax()
    {
        var root = CreateTempSceneRoot(
            """
            {
              "asset": { "version": "1.1" }
            }
            """);

        try
        {
            var extent = new SceneExtent(-157.9, 21.2, -157.8, 21.3, ZMin: 12.5, ZMax: 148.75);
            var input = await OpenUsdSceneManifestReader.ReadAsync(
                CreateDataset(root),
                new OpenUsdSceneManifestReader.SceneDatasetRecordView(extent, "EPSG:4979"),
                manifestUrl: "https://example.test/scenes/scene-1/exports/openusd/stage.usda",
                tilesetUrl: "https://example.test/scenes/scene-1/tileset.json",
                accessEnvelopeUrl: null,
                CancellationToken.None);

            input.Extent.Should().NotBeNull();
            input.Extent!.MinHeight.Should().Be(12.5);
            input.Extent.MaxHeight.Should().Be(148.75);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [UnitTest]
    public async Task ReadAsync_ObjectStoreAuthoritativeScene_ReadsTilesetWithoutLocalFiles()
    {
        var missingRoot = Path.Join(Path.GetTempPath(), "honua-openusd-missing-" + Guid.NewGuid().ToString("N"));
        var dataset = new SceneDataset
        {
            Id = "scene-obj",
            Name = "Object Scene",
            AssetRoot = missingRoot,
            AssetStoragePrefix = "scenes/scene-obj",
            TilesetFileName = "tileset.json",
        };
        var tilesetBytes = System.Text.Encoding.UTF8.GetBytes("""
            {
              "asset": { "version": "1.1" },
              "extras": { "bounds": { "west": -1, "south": 1, "east": 2, "north": 3, "minHeight": 5, "maxHeight": 50 } }
            }
            """);
        var reader = new StubOriginReader(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["tileset.json"] = tilesetBytes,
        });

        var input = await OpenUsdSceneManifestReader.ReadAsync(
            dataset,
            record: null,
            manifestUrl: "https://example.test/scenes/scene-obj/exports/openusd/stage.usda",
            tilesetUrl: "https://example.test/scenes/scene-obj/tileset.json",
            accessEnvelopeUrl: null,
            reader,
            CancellationToken.None);

        input.Extent.Should().NotBeNull();
        input.Extent!.MinHeight.Should().Be(5);
        input.Extent.MaxHeight.Should().Be(50);
    }

    private sealed class StubOriginReader(IReadOnlyDictionary<string, byte[]> files)
        : Honua.Core.Features.Scene.Abstractions.ISceneObjectOriginReader
    {
        public bool IsObjectStoreAuthoritative(SceneDataset scene) => true;

        public Task<Honua.Core.Features.Scene.Domain.SceneObjectAssetMetadata?> GetMetadataAsync(
            SceneDataset scene,
            string relativeAssetPath,
            CancellationToken cancellationToken = default)
        {
            if (!files.TryGetValue(relativeAssetPath, out var bytes))
            {
                return Task.FromResult<Honua.Core.Features.Scene.Domain.SceneObjectAssetMetadata?>(null);
            }

            return Task.FromResult<Honua.Core.Features.Scene.Domain.SceneObjectAssetMetadata?>(
                new Honua.Core.Features.Scene.Domain.SceneObjectAssetMetadata
                {
                    RelativePath = relativeAssetPath,
                    ContentType = "application/json",
                    ContentLength = bytes.Length,
                    ETag = "\"stub\"",
                    LastModifiedUtc = DateTimeOffset.UtcNow,
                });
        }

        public Task<Honua.Core.Features.Scene.Domain.SceneObjectAssetReadResult> OpenReadAsync(
            SceneDataset scene,
            Honua.Core.Features.Scene.Domain.SceneObjectAssetMetadata metadata,
            Honua.Core.Features.Scene.Domain.SceneByteRange? range = null,
            CancellationToken cancellationToken = default)
        {
            if (!files.TryGetValue(metadata.RelativePath, out var bytes))
            {
                return Task.FromResult(Honua.Core.Features.Scene.Domain.SceneObjectAssetReadResult.NotFound());
            }

            return Task.FromResult(Honua.Core.Features.Scene.Domain.SceneObjectAssetReadResult.Found(metadata, new MemoryStream(bytes)));
        }
    }

    private static SceneDataset CreateDataset(string root) => new()
    {
        Id = "scene-1",
        Name = "Scene One",
        AssetRoot = root,
        TilesetFileName = "tileset.json"
    };

    private static string CreateTempSceneRoot(
        string tilesetJson,
        params (string RelativePath, string Content)[] additionalFiles)
    {
        // `root` is absolute; "tileset.json" is a relative literal, and
        // `relativePath` below is always a relative literal supplied by callers
        // in this file's test cases, so Path.Combine cannot silently drop
        // earlier arguments.
        var root = Path.Join(Path.GetTempPath(), "honua-openusd-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Join(root, "tileset.json"), tilesetJson);

        foreach (var (relativePath, content) in additionalFiles)
        {
            var path = Path.Join(root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        return root;
    }
}

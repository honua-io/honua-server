// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Scene;
using Honua.Scene.Grpc;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed class SceneAndTileGrpcHardeningTests
{
    [UnitTest]
    public async Task ListScenes_OffsetPlusMaxIntPageSize_DoesNotOverflow()
    {
        var datasets = new Dictionary<string, SceneDataset>(StringComparer.Ordinal)
        {
            ["scene-a"] = CreatePublicDataset("scene-a", "Scene A", "/tmp/scene-a"),
            ["scene-b"] = CreatePublicDataset("scene-b", "Scene B", "/tmp/scene-b")
        };
        var options = new SceneDatasetOptions
        {
            Datasets =
            [
                new SceneDatasetEntry { Id = "scene-a", Name = "Scene A", AssetRoot = "/tmp/scene-a" },
                new SceneDatasetEntry { Id = "scene-b", Name = "Scene B", AssetRoot = "/tmp/scene-b" }
            ]
        };
        var service = new HonuaSceneGrpcService(
            new DictionarySceneRegistry(datasets),
            Options.Create(options),
            NullLogger<HonuaSceneGrpcService>.Instance);

        var response = await service.ListScenes(
            new Proto.ListScenesRequest
            {
                PageToken = SceneCatalogPageToken.Encode(1),
                PageSize = int.MaxValue
            },
            CreateCallContext(CancellationToken.None));

        response.Scenes.Should().ContainSingle(scene => scene.SceneId == "scene-b");
        response.NextPageToken.Should().BeEmpty();
    }

    [UnitTest]
    public async Task StreamTiles_ForwardsCallCancellationTokenToResponseStreamWriteAsync()
    {
        var tempRoot = Path.Join(Path.GetTempPath(), "honua-grpc-tile-ct-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            await WriteSampleTilesetAsync(tempRoot);
            var dataset = CreatePublicDataset("scene-stream", "Stream Scene", tempRoot) with { TilesetFileName = "tileset.json" };
            var service = new HonuaTileGrpcService(
                new DictionarySceneRegistry(new Dictionary<string, SceneDataset>(StringComparer.Ordinal) { ["scene-stream"] = dataset }),
                NullLogger<HonuaTileGrpcService>.Instance);

            using var cts = new CancellationTokenSource();
            var writer = new RecordingStreamWriter();

            await service.StreamTiles(
                new Proto.StreamTilesRequest { SceneId = "scene-stream" },
                writer,
                CreateCallContext(cts.Token));

            writer.WrittenCount.Should().Be(1);
            writer.ObservedTokens.Should().ContainSingle().Which.Should().Be(cts.Token);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StreamTiles_FreshReplica_HydratesOnlyAfterAuthorization(bool allowAnonymous)
    {
        var assetRoot = Path.Join(Path.GetTempPath(), "honua-grpc-hydrate-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dataset = CreatePublicDataset("scene-fresh", "Fresh Scene", assetRoot) with
            {
                AccessPolicy = new AccessPolicy { AllowAnonymous = allowAnonymous }
            };
            var hydrator = new SampleTilesetHydrator();
            var service = new HonuaTileGrpcService(
                new DictionarySceneRegistry(new Dictionary<string, SceneDataset>(StringComparer.Ordinal) { ["scene-fresh"] = dataset }),
                NullLogger<HonuaTileGrpcService>.Instance,
                hydrator: hydrator);
            var writer = new RecordingStreamWriter();

            var stream = () => service.StreamTiles(
                new Proto.StreamTilesRequest { SceneId = "scene-fresh" }, writer, CreateCallContext(CancellationToken.None));

            if (allowAnonymous)
            {
                await stream();
                writer.WrittenCount.Should().Be(1);
            }
            else
            {
                await stream.Should().ThrowAsync<RpcException>();
            }

            hydrator.Hydrated.Should().Be(allowAnonymous);
        }
        finally
        {
            if (Directory.Exists(assetRoot))
            {
                Directory.Delete(assetRoot, recursive: true);
            }
        }
    }

    [UnitTest]
    public async Task StreamTiles_WithNestedTilesetAndContentsArray_StreamsEveryTile()
    {
        var tempRoot = CreateTempDirectory("honua-grpc-nested-");
        try
        {
            var (rootBytes, nestedBytes, leafBytes) = await WriteNestedTilesetFixtureAsync(tempRoot);
            var service = CreateTileService("scene-nested", tempRoot);
            var writer = new RecordingStreamWriter();

            await service.StreamTiles(new Proto.StreamTilesRequest { SceneId = "scene-nested" }, writer, CreateCallContext(CancellationToken.None));

            writer.Messages.Select(m => (m.Node.NodeId, m.ContentType, m.Content.ToByteArray())).Should().BeEquivalentTo(
                [("0-c0", Proto.TileContentType.Glb, rootBytes), ("0-c1", Proto.TileContentType.B3Dm, nestedBytes), ("0-c1-0", Proto.TileContentType.Glb, leafBytes)],
                options => options.WithStrictOrdering());

            var single = await service.GetTile(new Proto.GetTileRequest { SceneId = "scene-nested", NodeId = "0-c1-0" }, CreateCallContext(CancellationToken.None));
            single.Tile.Content.ToByteArray().Should().Equal(leafBytes);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task StreamTiles_WithMissingNestedTileset_ThrowsNotFound()
    {
        var tempRoot = CreateTempDirectory("honua-grpc-nested-missing-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempRoot, "tileset.json"),
                """{"asset":{"version":"1.1"},"geometricError":100,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":10,"content":{"uri":"sub/missing.json"}}}""");
            var service = CreateTileService("scene-nested-missing", tempRoot);

            var act = () => service.StreamTiles(new Proto.StreamTilesRequest { SceneId = "scene-nested-missing" }, new RecordingStreamWriter(), CreateCallContext(CancellationToken.None));

            var ex = await act.Should().ThrowAsync<RpcException>();
            ex.Which.StatusCode.Should().Be(StatusCode.NotFound);
            ex.Which.Status.Detail.Should().Contain("sub/missing.json");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task StreamTiles_WithCyclicNestedTileset_ThrowsInvalidArgument()
    {
        var tempRoot = CreateTempDirectory("honua-grpc-nested-cycle-");
        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempRoot, "tileset.json"),
                """{"asset":{"version":"1.1"},"geometricError":100,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":10,"content":{"uri":"a.json"}}}""");
            await File.WriteAllTextAsync(
                Path.Join(tempRoot, "a.json"),
                """{"asset":{"version":"1.1"},"geometricError":10,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":5,"content":{"uri":"tileset.json"}}}""");
            var service = CreateTileService("scene-nested-cycle", tempRoot);

            var act = () => service.StreamTiles(new Proto.StreamTilesRequest { SceneId = "scene-nested-cycle" }, new RecordingStreamWriter(), CreateCallContext(CancellationToken.None));

            var ex = await act.Should().ThrowAsync<RpcException>();
            ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
            ex.Which.Status.Detail.Should().Contain("Cyclic nested tileset");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task StreamTiles_WhenNestedTilesetChangesOnDisk_InvalidatesCatalogCache()
    {
        var tempRoot = CreateTempDirectory("honua-grpc-nested-cache-");
        try
        {
            var (nestedPath, firstBytes, secondBytes) = await WriteNestedCacheFixtureAsync(tempRoot);
            var service = CreateTileService("scene-nested-cache", tempRoot);

            (await StreamAllTilesAsync(service, "scene-nested-cache"))
                .Should().ContainSingle().Which.Content.ToByteArray().Should().Equal(firstBytes);

            var originalUtc = File.GetLastWriteTimeUtc(nestedPath);
            await File.WriteAllTextAsync(nestedPath, SingleTileTilesetJson("second.glb"));
            File.SetLastWriteTimeUtc(nestedPath, originalUtc.AddSeconds(2));

            (await StreamAllTilesAsync(service, "scene-nested-cache"))
                .Should().ContainSingle().Which.Content.ToByteArray().Should().Equal(secondBytes);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("tile in the main tileset", "0-0")]
    [InlineData("tile that refers to a nested tileset", "0-1")]
    [InlineData("tile inside a nested tileset", "0-1-ext")]
    public async Task StreamTiles_TilePositionedByATransform_IsRefusedByName(string position, string nodeId)
    {
        const string Moved = "1,0,0,0,0,1,0,0,0,0,1,0,100,0,0,1";
        var tempRoot = CreateTempDirectory("honua-grpc-transform-");
        try
        {
            await WriteTransformFixtureAsync(tempRoot, id => id == nodeId ? Moved : IdentityTransform);
            var service = CreateTileService("scene-transform", tempRoot);

            var act = () => StreamAllTilesAsync(service, "scene-transform");

            var ex = await act.Should().ThrowAsync<RpcException>(position);
            ex.Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
            ex.Which.Status.Detail.Should().Contain($"'{nodeId}'").And.Contain("transform");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task StreamTiles_IdentityTransforms_StreamsEveryTile()
    {
        var tempRoot = CreateTempDirectory("honua-grpc-identity-");
        try
        {
            await WriteTransformFixtureAsync(tempRoot, static _ => IdentityTransform);

            (await StreamAllTilesAsync(CreateTileService("scene-identity", tempRoot), "scene-identity")).Should().HaveCount(2);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("..")]
    [InlineData("../sub/..")]
    public async Task StreamTiles_ContentPathNamesNoFile_IsRefusedWithTheTileName(string uri)
    {
        var tempRoot = CreateTempDirectory("honua-grpc-no-file-");
        try
        {
            await WriteNestedCacheFixtureAsync(tempRoot);
            await File.WriteAllTextAsync(Path.Join(tempRoot, "sub", "child.json"), SingleTileTilesetJson(uri));

            var act = () => StreamAllTilesAsync(CreateTileService("scene-no-file", tempRoot), "scene-no-file");

            var ex = await act.Should().ThrowAsync<RpcException>();
            ex.Which.StatusCode.Should().Be(StatusCode.InvalidArgument);
            ex.Which.Status.Detail.Should().Contain($"'{uri}'").And.Contain("'0-ext'");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task TileRequests_NestedTilesetNamesAFileBesideTheScene_AreNotFoundAndSendNothing()
    {
        var parent = CreateTempDirectory("honua-grpc-outside-");
        try
        {
            var sceneRoot = Directory.CreateDirectory(Path.Join(parent, "scene")).FullName;
            await File.WriteAllBytesAsync(Path.Join(parent, "outside.glb"), [0x0F]);
            await WriteNestedCacheFixtureAsync(sceneRoot);
            await File.WriteAllTextAsync(Path.Join(sceneRoot, "sub", "child.json"), SingleTileTilesetJson("../../outside.glb"));
            var service = CreateTileService("scene-outside", sceneRoot);
            var writer = new RecordingStreamWriter();

            var stream = () => service.StreamTiles(new Proto.StreamTilesRequest { SceneId = "scene-outside" }, writer, CreateCallContext(CancellationToken.None));
            var single = () => service.GetTile(new Proto.GetTileRequest { SceneId = "scene-outside", NodeId = "0-ext" }, CreateCallContext(CancellationToken.None));

            (await stream.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
            (await single.Should().ThrowAsync<RpcException>()).Which.StatusCode.Should().Be(StatusCode.NotFound);
            writer.Messages.Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    private const string IdentityTransform = "1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1";

    private static async Task WriteTransformFixtureAsync(string tempRoot, Func<string, string> transformOf)
    {
        string Tile(string nodeId, string uri)
            => $$$"""{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":1,"transform":[{{{transformOf(nodeId)}}}],"content":{"uri":"{{{uri}}}"}}""";

        await File.WriteAllBytesAsync(Path.Join(tempRoot, "tile.glb"), [0x01]);
        await File.WriteAllTextAsync(
            Path.Join(tempRoot, "tileset.json"),
            $$$"""{"asset":{"version":"1.1"},"geometricError":10,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":5,"children":[{{{Tile("0-0", "tile.glb")}}},{{{Tile("0-1", "child.json")}}}]}}""");
        await File.WriteAllTextAsync(
            Path.Join(tempRoot, "child.json"),
            $$$"""{"asset":{"version":"1.1"},"geometricError":5,"root":{{{Tile("0-1-ext", "tile.glb")}}}}""");
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Join(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static HonuaTileGrpcService CreateTileService(string sceneId, string assetRoot)
    {
        var dataset = CreatePublicDataset(sceneId, sceneId, assetRoot) with { TilesetFileName = "tileset.json" };
        return new HonuaTileGrpcService(
            new DictionarySceneRegistry(new Dictionary<string, SceneDataset>(StringComparer.Ordinal) { [sceneId] = dataset }),
            NullLogger<HonuaTileGrpcService>.Instance);
    }

    private static async Task<List<Proto.Tile>> StreamAllTilesAsync(HonuaTileGrpcService service, string sceneId)
    {
        var writer = new RecordingStreamWriter();
        await service.StreamTiles(new Proto.StreamTilesRequest { SceneId = sceneId }, writer, CreateCallContext(CancellationToken.None));
        return writer.Messages;
    }

    private static string SingleTileTilesetJson(string uri)
        => """{"asset":{"version":"1.1"},"geometricError":10,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":5,"content":{"uri":"__URI__"}}}"""
            .Replace("__URI__", uri, StringComparison.Ordinal);

    private static async Task<(byte[] Root, byte[] Nested, byte[] Leaf)> WriteNestedTilesetFixtureAsync(string tempRoot)
    {
        Directory.CreateDirectory(Path.Join(tempRoot, "sub"));
        byte[] rootBytes = [0x67, 0x6C, 0x54, 0x46, 0x01];
        byte[] nestedBytes = [0x62, 0x33, 0x64, 0x6D, 0x02];
        byte[] leafBytes = [0x67, 0x6C, 0x54, 0x46, 0x03];
        await File.WriteAllBytesAsync(Path.Join(tempRoot, "root.glb"), rootBytes);
        await File.WriteAllBytesAsync(Path.Join(tempRoot, "sub", "mesh.b3dm"), nestedBytes);
        await File.WriteAllBytesAsync(Path.Join(tempRoot, "sub", "leaf.glb"), leafBytes);
        await File.WriteAllTextAsync(
            Path.Join(tempRoot, "tileset.json"),
            """{"asset":{"version":"1.1"},"geometricError":100,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":10,"contents":[{"uri":"root.glb"},{"uri":"sub/child.json"}]}}""");
        await File.WriteAllTextAsync(
            Path.Join(tempRoot, "sub", "child.json"),
            """{"asset":{"version":"1.1"},"geometricError":10,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":5,"content":{"uri":"mesh.b3dm"},"children":[{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":1,"content":{"uri":"leaf.glb"}}]}}""");
        return (rootBytes, nestedBytes, leafBytes);
    }

    private static async Task<(string NestedPath, byte[] First, byte[] Second)> WriteNestedCacheFixtureAsync(string tempRoot)
    {
        Directory.CreateDirectory(Path.Join(tempRoot, "sub"));
        byte[] firstBytes = [0x01, 0x02];
        byte[] secondBytes = [0x03, 0x04];
        var nestedPath = Path.Join(tempRoot, "sub", "child.json");
        await File.WriteAllBytesAsync(Path.Join(tempRoot, "sub", "first.glb"), firstBytes);
        await File.WriteAllBytesAsync(Path.Join(tempRoot, "sub", "second.glb"), secondBytes);
        await File.WriteAllTextAsync(Path.Join(tempRoot, "tileset.json"), SingleTileTilesetJson("sub/child.json"));
        await File.WriteAllTextAsync(nestedPath, SingleTileTilesetJson("first.glb"));
        return (nestedPath, firstBytes, secondBytes);
    }

    private sealed class SampleTilesetHydrator : ISceneAssetHydrator
    {
        public bool Hydrated { get; private set; }

        public Task EnsureLocalAsync(SceneDataset scene, CancellationToken cancellationToken = default)
        {
            Hydrated = true;
            Directory.CreateDirectory(scene.AssetRoot);
            return WriteSampleTilesetAsync(scene.AssetRoot);
        }
    }

    private static SceneDataset CreatePublicDataset(string id, string name, string assetRoot) => new()
    {
        Id = id,
        Name = name,
        AssetRoot = assetRoot,
        AccessPolicy = new AccessPolicy { AllowAnonymous = true }
    };

    private static async Task WriteSampleTilesetAsync(string tempRoot)
    {
        await File.WriteAllTextAsync(
            Path.Join(tempRoot, "tileset.json"),
            """{"asset":{"version":"1.1"},"geometricError":100,"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]},"geometricError":10,"content":{"uri":"root.glb"}}}""");
        await File.WriteAllBytesAsync(Path.Join(tempRoot, "root.glb"), [0x67, 0x6C, 0x54, 0x46]);
    }

    private static TestServerCallContext CreateCallContext(CancellationToken cancellationToken)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var context = new TestServerCallContext(cancellationToken);
        context.UserState["__HttpContext"] = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity())
        };
        return context;
    }

    private sealed class DictionarySceneRegistry(IReadOnlyDictionary<string, SceneDataset> datasets) : ISceneDatasetRegistry
    {
        public ValueTask<SceneDataset?> FindAsync(string id, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(datasets.TryGetValue(id, out var dataset) ? dataset : null);
    }

    private sealed class RecordingStreamWriter : IServerStreamWriter<Proto.Tile>
    {
        public int WrittenCount { get; private set; }
        public List<Proto.Tile> Messages { get; } = [];
        public List<CancellationToken> ObservedTokens { get; } = [];
        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(Proto.Tile message)
        {
            WrittenCount++;
            Messages.Add(message);
            ObservedTokens.Add(CancellationToken.None);
            return Task.CompletedTask;
        }

        public Task WriteAsync(Proto.Tile message, CancellationToken cancellationToken)
        {
            WrittenCount++;
            Messages.Add(message);
            ObservedTokens.Add(cancellationToken);
            return Task.CompletedTask;
        }
    }

    private sealed class TestServerCallContext(CancellationToken cancellationToken) : ServerCallContext
    {
        private readonly Metadata _responseTrailers = new();

        protected override string MethodCore => "/geospatial.v1.SceneService/ListScenes";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "127.0.0.1";
        protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
        protected override Metadata RequestHeadersCore => new();
        protected override CancellationToken CancellationTokenCore => cancellationToken;
        protected override Metadata ResponseTrailersCore => _responseTrailers;
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore => new(null, []);

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
            Task.CompletedTask;
    }
}

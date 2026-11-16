// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit;
using Microsoft.Extensions.Configuration;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class SceneGrpcIntegrationTests
{
    // One host per class. The cases read the configured scenes and the extent scene; the one
    // case that registers a scene uses its own id, and both registered rows are removed when
    // the host stops.
    public sealed class SceneHost : IAsyncLifetime
    {
        private readonly string _missingTilesetRoot = CreateMissingTilesetRoot();
        private readonly string _malformedTilesetRoot = CreateMalformedTilesetRoot();
        private readonly string _oversizedTileRoot = CreateOversizedTileRoot();
        private GrpcChannel? _channel;

        public SceneHost()
        {
            Fixture = new WebAppFixture().ConfigureWebHost(builder =>
                builder.ConfigureAppConfiguration((_, configuration) =>
                    configuration.AddInMemoryCollection(SceneConfiguration())));
        }

        internal WebAppFixture Fixture { get; }
        internal string MissingContentRoot { get; } = CreateMissingContentTilesetRoot();
        internal Proto.SceneService.SceneServiceClient SceneClient { get; private set; } = null!;
        internal Proto.TileService.TileServiceClient TileClient { get; private set; } = null!;
        internal Proto.ElevationService.ElevationServiceClient ElevationClient { get; private set; } = null!;
        internal Metadata Headers { get; } = [];

        public async Task InitializeAsync()
        {
            await Fixture.InitializeAsync();

            // gRPC-Web over HTTP/1.1: the in-memory test server does not support HTTP/2.
            var grpcWebHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, Fixture.CreateHandler());
            _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = grpcWebHandler });
            SceneClient = new Proto.SceneService.SceneServiceClient(_channel);
            TileClient = new Proto.TileService.TileServiceClient(_channel);
            ElevationClient = new Proto.ElevationService.ElevationServiceClient(_channel);

            if (Fixture.CurrentSchema is not null)
            {
                Headers.Add("X-Honua-Test-Schema", Fixture.CurrentSchema);
            }

            await RegisterExtentSceneAsync();
        }

        public async Task DisposeAsync()
        {
            _channel?.Dispose();
            await DeleteRegisteredScenesAsync();
            await Fixture.DisposeAsync();

            foreach (var root in new[] { MissingContentRoot, _missingTilesetRoot, _malformedTilesetRoot, _oversizedTileRoot })
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, recursive: true);
                    }
                }
                catch (IOException)
                {
                    // Best-effort cleanup of the temp fixture root.
                }
            }
        }

        // Scene 0 is the canonical fixture tileset. Scene 1 references a content uri that is not
        // on disk (GetTile NotFound). Scene 2 has no tileset.json (LoadCatalogAsync NotFound).
        // Scene 3 has a tileset.json that deserializes to null (LoadTilesetAsync Internal).
        // Scene 4 has root content above MaxTileContentBytes (ResourceExhausted).
        private Dictionary<string, string?> SceneConfiguration() => new()
        {
            ["Scenes:Datasets:0:Id"] = FixtureSceneId,
            ["Scenes:Datasets:0:Name"] = "Honua Fixture Tileset",
            ["Scenes:Datasets:0:Description"] = "Static 3D Tiles fixture used by gRPC tests",
            ["Scenes:Datasets:0:AssetRoot"] = ResolveFixtureRoot(),
            ["Scenes:Datasets:1:Id"] = MissingContentSceneId,
            ["Scenes:Datasets:1:Name"] = "Missing Content Tileset",
            ["Scenes:Datasets:1:AssetRoot"] = MissingContentRoot,
            ["Scenes:Datasets:2:Id"] = MissingTilesetSceneId,
            ["Scenes:Datasets:2:Name"] = "Missing Tileset",
            ["Scenes:Datasets:2:AssetRoot"] = _missingTilesetRoot,
            ["Scenes:Datasets:3:Id"] = MalformedTilesetSceneId,
            ["Scenes:Datasets:3:Name"] = "Malformed Tileset",
            ["Scenes:Datasets:3:AssetRoot"] = _malformedTilesetRoot,
            ["Scenes:Datasets:4:Id"] = OversizedTileSceneId,
            ["Scenes:Datasets:4:Name"] = "Oversized Tile",
            ["Scenes:Datasets:4:AssetRoot"] = _oversizedTileRoot,
        };

        // A database-backed scene with a persisted extent, so the ListScenes spatial filter
        // has a footprint to include or exclude (configuration scenes carry no extent).
        private async Task RegisterExtentSceneAsync()
            => await Fixture.GetService<ISceneRegistrationService>().RegisterAsync(new SceneDatasetRecord
            {
                DatasetId = Guid.NewGuid(),
                Id = ExtentSceneId,
                Name = "Extent Scene",
                AssetRoot = MissingContentRoot,
                TilesetFileName = "tileset.json",
                DatasetType = SceneDatasetType.HostedTiles,
                Extent = new SceneExtent(ExtentXMin, ExtentYMin, ExtentXMax, ExtentYMax),
                CachePolicy = SceneCachePolicy.Default,
                IsPublic = true,
                Status = SceneDatasetStatus.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = "test",
            });

        // honua.scene_datasets is process-global, outside the per-host schema, and the default
        // seed of every other host leaves these two ids alone (tests/seed/server.yaml). Rows
        // left behind would break the next registration on the unique id constraint.
        private Task DeleteRegisteredScenesAsync()
            => Fixture.Postgres.ApplyGlobalSeedSqlAsync(
                $"DELETE FROM honua.scene_datasets WHERE id IN ('{ExtentSceneId}', '{InactiveSceneId}');");
    }
}

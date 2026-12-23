// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Publishing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Conversion;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Infrastructure.Scene;
using Honua.Scene.Assets;
using Honua.Scene.Grpc;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Scene.UnitTests;

public sealed class AuditFixPlatform_SceneTests : IDisposable
{
    private readonly string _tempDir;

    public AuditFixPlatform_SceneTests()
    {
        _tempDir = Path.Join(Path.GetTempPath(), $"honua-scene-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp dir.
        }
    }

    [UnitTest]
    public void SCND01_SceneGlbAssetReader_AliasedStructuralMetadataStringBomb_ThrowsInvalidData()
    {
        var glb = BuildStructuralMetadataGlb(propertyCount: 300, scalarTruncated: false);

        var act = () => SceneGlbAssetReader.Read(
            glb,
            SceneAffineTransform.Identity,
            upAxis: "Z",
            _ => throw new InvalidDataException("No external assets."),
            CancellationToken.None);

        act.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    public void SCND02_GltfModelNormalizer_TruncatedStructuralScalar_ThrowsValidationException()
    {
        var glb = BuildStructuralMetadataGlb(propertyCount: 1, scalarTruncated: true);

        var act = () => GltfModelNormalizer.NormalizeToGlb(glb, "truncated.glb", null, CancellationToken.None);

        act.Should().Throw<ValidationException>();
    }

    [UnitTest]
    public async Task SCND03_HostedScenePublishPipeline_ConflictingPublish_DoesNotOverwriteWinnerObjectStoreAssets()
    {
        var storage = new InMemoryCloudFileStorage();
        var registration = new StubRegistrationService();
        var env = new TestHostEnvironment { ContentRootPath = _tempDir };
        var serverOpts = new SceneGenerationServerOptions { OutputRoot = _tempDir };

        await HostedScenePublishPipeline.StageAndPublishAsync(new HostedScenePublishRequest
        {
            SceneId = "conflict-scene",
            DisplayName = "Winner A",
            IntentId = "intent-a",
            ContentRootPath = env.ContentRootPath,
            OutputRoot = serverOpts.OutputRoot,
            TilesetJsonBytes = Encoding.UTF8.GetBytes("{\"owner\":\"A\"}"),
            Tiles = new Dictionary<string, byte[]>(),
            Extent = new SceneExtent(-122.5, 37.7, -122.4, 37.8, 0, 50),
            ContentKind = SceneContentKind.Vector3D,
            CacheMaxAgeSeconds = 60,
            CreatedBy = "tester",
            Storage = storage,
            Job = await SceneJobTestSupport.AdmitAsync(),
            Registration = registration,
            OnOverwroteStaleFinalDir = _ => { },
            OnStagingCleanupFailed = (_, _) => { },
        }, CancellationToken.None);

        var winnerRecord = registration.Records.Single(r => r.Id == "conflict-scene");
        winnerRecord.AssetStoragePrefix.Should().NotBeNullOrWhiteSpace();
        var winnerKey = $"{winnerRecord.AssetStoragePrefix}/tileset.json";
        var beforeBytes = await storage.DownloadBytesAsync(winnerKey, CancellationToken.None);
        beforeBytes.Should().NotBeNull();
        Encoding.UTF8.GetString(beforeBytes!).Should().Be("{\"owner\":\"A\"}");

        // Second concurrent publish conflicts at registration.
        // Clear the preflight visibility by hiding the winner record while forcing RejectNextRegistration.
        registration.Records.Clear();
        registration.RejectNextRegistration = true;
        var act = async () => await HostedScenePublishPipeline.StageAndPublishAsync(new HostedScenePublishRequest
        {
            SceneId = "conflict-scene",
            DisplayName = "Loser B",
            IntentId = "intent-b",
            ContentRootPath = env.ContentRootPath,
            OutputRoot = serverOpts.OutputRoot,
            TilesetJsonBytes = Encoding.UTF8.GetBytes("{\"owner\":\"B\"}"),
            Tiles = new Dictionary<string, byte[]>(),
            Extent = new SceneExtent(-122.5, 37.7, -122.4, 37.8, 0, 50),
            ContentKind = SceneContentKind.Vector3D,
            CacheMaxAgeSeconds = 60,
            CreatedBy = "tester",
            Storage = storage,
            Job = await SceneJobTestSupport.AdmitAsync(),
            Registration = registration,
            OnOverwroteStaleFinalDir = _ => { },
            OnStagingCleanupFailed = (_, _) => { },
        }, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();

        var afterBytes = await storage.DownloadBytesAsync(winnerKey, CancellationToken.None);
        afterBytes.Should().NotBeNull();
        Encoding.UTF8.GetString(afterBytes!).Should().Be("{\"owner\":\"A\"}");
    }

    [UnitTest]
    public void SCND04_ResolveSceneAccess_DisjointAllowedRoles_FailsClosed()
    {
        var layerPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["roleA"] };
        var parentServicePolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["roleB"] };

        var act = () => SceneTilesPublishExecutor.ResolveSceneAccess(layerPolicy, [parentServicePolicy]);
        act.Should().Throw<ValidationException>()
            .WithMessage("*disjoint AllowedRoles*");
    }

    [UnitTest]
    public async Task SCND04_SceneTilesPublishExecutor_HonorsParentServiceAccessPolicy()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "protected_buildings" },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["bind-1"],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
                GeometryType = MetadataV2GeometryType.Polygon,
                PrimaryGeometryField = "shape"
            },
            AccessPolicy = null
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "private_svc" },
            AccessPolicy = new AccessPolicy
            {
                AllowAnonymous = false,
                AllowedRoles = ["analyst"]
            }
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "pub_buildings" },
            ServiceId = "svc-1",
            ResourceId = "res-1",
            LayerIndex = 0
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-1", Name = "bind-1" },
            ResourceId = "res-1",
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "features:42",
            StorageLayerId = 42
        };

        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [resource],
            Services = [service],
            Publications = [publication],
            StorageBindings = [binding]
        };

        var metadataProvider = new TestMetadataV2GraphProvider(graph);
        var featureSource = new StubFeatureSource
        {
            Features =
            [
                new SceneFeature
                {
                    Id = 1,
                    Geometry = new SceneFeatureGeometry
                    {
                        Kind = SceneGeometryKind.Polygon,
                        Vertices =
                        [
                            new SceneVertex(-122.4, 37.8, 0),
                            new SceneVertex(-122.39, 37.8, 0),
                            new SceneVertex(-122.39, 37.81, 0),
                            new SceneVertex(-122.4, 37.8, 0)
                        ]
                    }
                }
            ]
        };
        var registration = new StubRegistrationService();
        var executor = new SceneTilesPublishExecutor(
            featureSource,
            metadataProvider,
            new TestHostEnvironment { ContentRootPath = _tempDir },
            Options.Create(new SceneGenerationServerOptions { OutputRoot = _tempDir }),
            NullLogger<SceneTilesPublishExecutor>.Instance,
            SceneJobTestSupport.CreateBudget(),
            EmptyServices.Instance,
            registration);

        var intent = PublishIntent.CreateDraft(
            intentId: "intent-scnd04",
            sourceKind: PublishSourceKind.FeatureLayer,
            sourceId: "42",
            targetKind: PublishTargetKind.SceneService,
            targetConfig: new Dictionary<string, string> { ["sceneId"] = "protected-scene" });

        await executor.RunDirectAsync(intent, CancellationToken.None);

        var record = registration.Records.Should().ContainSingle().Subject;
        record.IsPublic.Should().BeFalse();
        record.RequiresAuth.Should().BeTrue();
        record.AllowedRoles.Should().BeEquivalentTo(["analyst"]);
    }

    [UnitTest]
    public void SCND05_I3sGeometryTranscoder_TriangulatesMultiPolygonPartsIndependently()
    {
        var partA = new List<SceneVertex>
        {
            new(-122.40, 37.80, 0),
            new(-122.39, 37.80, 0),
            new(-122.39, 37.81, 0),
            new(-122.40, 37.81, 0)
        };
        var partB = new List<SceneVertex>
        {
            new(-122.30, 37.80, 0),
            new(-122.29, 37.80, 0),
            new(-122.29, 37.81, 0),
            new(-122.30, 37.81, 0)
        };
        var feature = new SceneFeature
        {
            Id = 1,
            Geometry = new SceneFeatureGeometry
            {
                Kind = SceneGeometryKind.Polygon,
                Vertices = [.. partA, .. partB],
                Parts = [partA, partB]
            }
        };

        var transcoded = I3sGeometryTranscoder.Transcode([feature], extrusion: null);

        transcoded.VertexCount.Should().Be(12);
    }

    [UnitTest]
    public void SCND06_TileStyleSpecWriter_EmitsTerminatingShowBranchForFirstMatchWins()
    {
        var symbology = new Symbology3D
        {
            Rules =
            [
                new Symbology3DRule
                {
                    Attribute = "status",
                    Comparison = Symbology3DComparison.Equals,
                    Value = "active",
                    Color = new Symbology3DColor(255, 0, 0),
                    Visible = null
                },
                new Symbology3DRule
                {
                    Attribute = "height",
                    Comparison = Symbology3DComparison.GreaterThan,
                    Value = "10",
                    Visible = false
                }
            ]
        };

        var spec = TileStyleSpecWriter.Build(symbology);

        spec.Style.Show.Should().NotBeNull();
        spec.Style.Show!.Conditions.Should().HaveCount(3);
        spec.Style.Show.Conditions[0][0].Should().Contain("status");
        spec.Style.Show.Conditions[0][1].Should().Be("true");
        spec.Style.Show.Conditions[1][0].Should().Contain("height");
        spec.Style.Show.Conditions[1][1].Should().Be("false");
        spec.Style.Show.Conditions[2].Should().Equal("true", "true");
    }

    [UnitTest]
    public void SCND07_I3sToTilesetConverter_FallsBackToLatestWkidWhenWkidIsZero()
    {
        var layer = new I3sSceneLayerDocument
        {
            LayerType = "3DObject",
            FullExtent = new I3sFullExtent
            {
                Xmin = -122.5,
                Ymin = 37.7,
                Xmax = -122.4,
                Ymax = 37.8,
                SpatialReference = new I3sSpatialReference
                {
                    Wkid = 0,
                    LatestWkid = 4326
                }
            }
        };

        var tileset = I3sToTilesetConverter.Convert(layer);

        tileset.Should().NotBeNull();
        tileset.Root.BoundingVolume.Region.Should().NotBeNull();
    }

    [UnitTest]
    public async Task SCND08_SceneTilesPublishExecutor_WillProduceVertices_RejectsDegenerateMultiPartLineWithValidationException()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-line", Name = "degenerate_lines" },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["bind-line"],
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true },
                GeometryType = MetadataV2GeometryType.LineString,
                PrimaryGeometryField = "shape"
            }
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-line", Name = "bind-line" },
            ResourceId = "res-line",
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "features:99",
            StorageLayerId = 99
        };
        var metadataProvider = new TestMetadataV2GraphProvider(new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [resource],
            StorageBindings = [binding]
        });

        var v0 = new SceneVertex(-122.4, 37.8, 0);
        var v1 = new SceneVertex(-122.39, 37.8, 0);
        var featureSource = new StubFeatureSource
        {
            Features =
            [
                new SceneFeature
                {
                    Id = 1,
                    Geometry = new SceneFeatureGeometry
                    {
                        Kind = SceneGeometryKind.LineString,
                        Vertices = [v0, v1],
                        Parts = [[v0], [v1]]
                    }
                }
            ]
        };

        var executor = new SceneTilesPublishExecutor(
            featureSource,
            metadataProvider,
            new TestHostEnvironment { ContentRootPath = _tempDir },
            Options.Create(new SceneGenerationServerOptions { OutputRoot = _tempDir }),
            NullLogger<SceneTilesPublishExecutor>.Instance,
            SceneJobTestSupport.CreateBudget(),
            EmptyServices.Instance,
            new StubRegistrationService());

        var intent = PublishIntent.CreateDraft(
            intentId: "intent-scnd08",
            sourceKind: PublishSourceKind.FeatureLayer,
            sourceId: "99",
            targetKind: PublishTargetKind.SceneService,
            targetConfig: new Dictionary<string, string> { ["sceneId"] = "degen-line-scene" });

        var act = async () => await executor.RunDirectAsync(intent, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [UnitTest]
    public async Task SCND09_SceneTilesetArchiveImporter_MalformedTransform_ThrowsValidationException()
    {
        using var zipStream = new MemoryStream();
        using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("tileset.json");
            await using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            await writer.WriteAsync("""
                {
                  "asset": { "version": "1.1" },
                  "root": {
                    "transform": [1, 2, 3],
                    "boundingVolume": { "box": [0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1] }
                  }
                }
                """);
        }

        var importer = new SceneTilesetArchiveImporter(
            new TestHostEnvironment { ContentRootPath = _tempDir },
            Options.Create(new SceneGenerationServerOptions { OutputRoot = _tempDir }),
            NullLogger<SceneTilesetArchiveImporter>.Instance,
            SceneJobTestSupport.CreateBudget(),
            new StubRegistrationService());

        var request = new SceneTilesetArchiveImportRequest(
            ArchiveBytes: zipStream.ToArray(),
            SceneId: "bad-transform",
            DisplayName: "Bad Transform");

        var act = async () => await importer.ImportAsync(request, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [UnitTest]
    public void SCND10_GltfModelNormalizer_RejectsB3dmRenamedToGlb()
    {
        var innerGlb = BuildMinimalValidGlb();
        var featureJson = Encoding.UTF8.GetBytes("{\"BATCH_LENGTH\":1}  ");
        var paddedFeatureLen = (featureJson.Length + 7) / 8 * 8;
        var paddedFeature = new byte[paddedFeatureLen];
        Array.Fill(paddedFeature, (byte)' ');
        featureJson.CopyTo(paddedFeature, 0);

        var totalLen = 28 + paddedFeatureLen + innerGlb.Length;
        var b3dm = new byte[totalLen];
        "b3dm"u8.CopyTo(b3dm.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(b3dm.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(b3dm.AsSpan(8, 4), (uint)totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(b3dm.AsSpan(12, 4), (uint)paddedFeatureLen);
        BinaryPrimitives.WriteUInt32LittleEndian(b3dm.AsSpan(16, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b3dm.AsSpan(20, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b3dm.AsSpan(24, 4), 0);
        paddedFeature.CopyTo(b3dm, 28);
        innerGlb.CopyTo(b3dm, 28 + paddedFeatureLen);

        var act = () => GltfModelNormalizer.NormalizeToGlb(b3dm, "disguised.glb", null, CancellationToken.None);

        act.Should().Throw<ValidationException>();
    }

    [UnitTest]
    public void SCND11_SceneGrpcMapping_ToExtent3D_PreservesZMinAndZMax()
    {
        var extent = new SceneExtent(-122.5, 37.7, -122.4, 37.8, ZMin: 120.5, ZMax: 450.25);

        var proto = SceneGrpcMapping.ToExtent3D(extent);

        proto.MinHeight.Should().Be(120.5);
        proto.MaxHeight.Should().Be(450.25);
    }

    private static byte[] BuildMinimalValidGlb()
    {
        var bin = new byte[36];
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(0, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(4, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(8, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(12, 4), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(16, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(20, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(24, 4), 0f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(28, 4), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(32, 4), 0f);

        var json = """
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 } }] }],
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
              "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 36 }],
              "buffers": [{ "byteLength": 36 }]
            }
            """;

        return PackGlb(json, bin);
    }

    private static byte[] BuildStructuralMetadataGlb(int propertyCount, bool scalarTruncated)
    {
        var bin = new byte[64];
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(12, 4), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(28, 4), 1f);
        if (!scalarTruncated)
        {
            Encoding.ASCII.GetBytes("0123456789abcdef").CopyTo(bin, 36);
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(52, 4), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(56, 4), 16);
        }

        var schemaProps = new StringBuilder();
        var tableProps = new StringBuilder();
        for (var i = 0; i < propertyCount; i++)
        {
            if (i > 0)
            {
                schemaProps.Append(',');
                tableProps.Append(',');
            }

            if (scalarTruncated)
            {
                schemaProps.Append(CultureInfo.InvariantCulture, $"\"p{i}\":{{\"type\":\"SCALAR\",\"componentType\":\"INT32\"}}");
                tableProps.Append(CultureInfo.InvariantCulture, $"\"p{i}\":{{\"values\":1}}");
            }
            else
            {
                schemaProps.Append(CultureInfo.InvariantCulture, $"\"p{i}\":{{\"type\":\"STRING\"}}");
                tableProps.Append(CultureInfo.InvariantCulture, $"\"p{i}\":{{\"values\":1,\"stringOffsets\":2}}");
            }
        }

        var bufferViews = scalarTruncated
            ? "[{\"buffer\":0,\"byteOffset\":0,\"byteLength\":36},{\"buffer\":0,\"byteOffset\":36,\"byteLength\":1}]"
            : "[{\"buffer\":0,\"byteOffset\":0,\"byteLength\":36},{\"buffer\":0,\"byteOffset\":36,\"byteLength\":16},{\"buffer\":0,\"byteOffset\":52,\"byteLength\":8}]";

        var json = $$"""
            {
              "asset": { "version": "2.0" },
              "scene": 0,
              "scenes": [{ "nodes": [0] }],
              "nodes": [{ "mesh": 0 }],
              "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 } }] }],
              "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
              "bufferViews": {{bufferViews}},
              "buffers": [{ "byteLength": {{bin.Length}} }],
              "extensions": {
                "EXT_structural_metadata": {
                  "schema": {
                    "id": "s",
                    "classes": {
                      "c": { "properties": { {{schemaProps}} } }
                    }
                  },
                  "propertyTables": [
                    { "class": "c", "count": 1, "properties": { {{tableProps}} } }
                  ]
                }
              }
            }
            """;

        return PackGlb(json, bin);
    }

    private static byte[] PackGlb(string json, byte[] bin)
    {
        var rawJson = Encoding.UTF8.GetBytes(json);
        var paddedJsonLen = (rawJson.Length + 3) / 4 * 4;
        var paddedBinLen = (bin.Length + 3) / 4 * 4;
        var totalLen = 12 + 8 + paddedJsonLen + 8 + paddedBinLen;
        var glb = new byte[totalLen];

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(0, 4), 0x46546C67);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLen);

        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12, 4), (uint)paddedJsonLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(16, 4), 0x4E4F534A);
        glb.AsSpan(20, paddedJsonLen).Fill(0x20);
        rawJson.CopyTo(glb, 20);

        var binOff = 20 + paddedJsonLen;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binOff, 4), (uint)paddedBinLen);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(binOff + 4, 4), 0x004E4942);
        bin.CopyTo(glb, binOff + 8);

        return glb;
    }
}

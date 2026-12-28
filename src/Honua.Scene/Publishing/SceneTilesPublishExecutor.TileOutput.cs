// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Scene.Assets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Scene;

internal sealed partial class SceneTilesPublishExecutor
{
    private const string TilesetFileName = "tileset.json";

    private const string I3sCapabilityKey = "serve.i3s-scene";

    private const string SingleTileFileName = "tile_0000.glb";

    // What shapes every tile of one generation: the extrusion, the symbology rules that apply to their
    // attributes' types, and the attributes the tiles publish.
    private sealed record SceneTileRendering
    {
        public required MetadataV2ExtrusionInfo? Extrusion { get; init; }

        public required Symbology3D? Symbology { get; init; }

        public required IReadOnlyDictionary<string, Symbology3DOperandKind> OperandKinds { get; init; }

        public required IReadOnlyList<SceneAttributeSchema> AttributeSchemas { get; init; }

        public SceneTileLayout Layout => new(Extrusion, AttributeSchemas, Symbology);

        // Bakes each feature's resolved color and opacity into the tile; without symbology the tile keeps
        // the plain white material.
        public byte[] BuildGlb(IReadOnlyList<SceneFeature> features, string generatorTag, List<string> warnings)
            => GeometryTileBuilder.BuildGlb(features, AttributeSchemas, Extrusion, generatorTag, warnings, ResolveSymbology(features));

        private ResolvedSymbology[]? ResolveSymbology(IReadOnlyList<SceneFeature> features)
            => Symbology is null
                ? null
                : [.. features.Select(feature => Symbology3DResolver.Resolve(Symbology, feature.Attributes, OperandKinds))];
    }

    // The collected features of one generation and where and how their tiles are staged.
    private sealed record SceneTileOutput
    {
        public required List<SceneFeature> Features { get; init; }

        public required SceneTileRendering Rendering { get; init; }

        public required double[] Bounds { get; init; }

        public required double MinHeight { get; init; }

        public required double MaxHeight { get; init; }

        public required SceneGenerationServerOptions ServerOptions { get; init; }

        public required string StagingDirectory { get; init; }

        public required List<string> Warnings { get; init; }

        // The job writing this output; every tile is measured against its limits before it is staged.
        public required SceneJobLease Job { get; init; }

        public TilesetStyleReference? StyleReference { get; init; }

        public double GeometricError => ComputeGeometricError(Bounds, MinHeight, MaxHeight);

        // Safe: every staged name is a fixed literal or a "tile_NNNN.glb" name built from a tile index,
        // never from external or dataset-controlled content, so the join cannot be rooted.
        public Task WriteAsync(string fileName, byte[] bytes, CancellationToken cancellationToken)
            => SceneOutputGuard.RunAsync(() => File.WriteAllBytesAsync(Path.Join(StagingDirectory, fileName), bytes, cancellationToken));
    }

    private static SceneTileRendering PlanRendering(
        MetadataV2Object resource,
        MetadataV2ExtrusionInfo? extrusion,
        IReadOnlyList<string> includeAttributes)
    {
        var operandKinds = SymbologyOperandKinds(resource);
        return new SceneTileRendering
        {
            Extrusion = extrusion,
            Symbology = KeepApplicableRules(resource.Symbology3D, operandKinds),
            OperandKinds = operandKinds,
            AttributeSchemas = BuildAttributeSchemas(resource, includeAttributes),
        };
    }

    // Writes the style-metadata contract sidecar that the tileset's extras advertise, so the JS client can apply
    // the attribute-driven 3D Tiles Styling expressions at runtime. A rule on a field the tiles do not publish
    // has no expression the client could evaluate, so its colors stay baked into the tiles only.
    private static async Task<TilesetStyleReference?> WriteStyleSidecarAsync(
        SceneTileOutput output,
        CancellationToken cancellationToken)
    {
        var rendering = output.Rendering;
        var unpublishedRuleFields = FindUnpublishedRuleFields(rendering.Symbology, rendering.AttributeSchemas);
        if (unpublishedRuleFields.Count > 0)
        {
            output.Warnings.Add(
                $"Symbology uses field(s) left out of includeAttributes ({string.Join(", ", unpublishedRuleFields)}); " +
                "colors are baked into the tiles and no style sidecar is written.");
            return null;
        }

        if (rendering.Symbology is null)
        {
            return null;
        }

        var styleSpec = TileStyleSpecWriter.Build(rendering.Symbology, rendering.AttributeSchemas);
        await output.WriteAsync(TileStyleSpecDefaults.FileName, TileStyleSpecWriter.Serialize(styleSpec), cancellationToken)
            .ConfigureAwait(false);
        return new TilesetStyleReference
        {
            Encoding = TileStyleSpecDefaults.Encoding,
            Version = TileStyleSpecDefaults.Version,
            Uri = TileStyleSpecDefaults.FileName
        };
    }

    // Small and medium datasets keep the byte-stable single-tile layout. The quadtree LOD layout starts once a
    // dataset crosses the configured threshold, or once its polygons would not fit the one mesh I3S can serve.
    private static async Task<int> WriteTilesAsync(SceneTileOutput output, CancellationToken cancellationToken)
    {
        try
        {
            return await output.Job.MeasureTilingAsync(() =>
                output.Features.Count >= output.ServerOptions.LodFeatureThreshold || ExceedsI3sMesh(output)
                    ? WriteLodTilesetAsync(output, cancellationToken)
                    : WriteSingleTileAsync(output, cancellationToken)).ConfigureAwait(false);
        }
        finally
        {
            output.Job.ObserveScratchDirectory(output.StagingDirectory);
        }
    }

    private static bool ExceedsI3sMesh(SceneTileOutput output)
        => output.Features[0].Geometry.Kind == SceneGeometryKind.Polygon
            && output.Features.Sum(feature => SceneOutputProjection.VertexCount(feature, output.Rendering.Extrusion))
                > I3sServingLimits.MaxMeshVertices;

    // Reads the staged tiles the way the I3S routes will, so the publisher learns now what those routes would answer.
    private async Task WarnWhenI3sCannotServeAsync(SceneTileOutput output, string sceneId, CancellationToken cancellationToken)
    {
        if (_services.GetService<II3sSceneResourceProvider>() is not { } i3s
            || _services.GetService<IConfiguration>() is not { } configuration
            || !CapabilityFlagOptions.IsExperimentalEnabled(configuration, I3sCapabilityKey))
        {
            return;
        }

        var availability = await i3s.GetResourcesAsync(
            new SceneDataset
            {
                Id = sceneId,
                Name = sceneId,
                AssetRoot = output.StagingDirectory,
                TilesetFileName = TilesetFileName,
                CachePolicy = new SceneCachePolicy(MaxAgeSeconds: 0, NoStore: true)
            },
            cancellationToken).ConfigureAwait(false);
        if (availability.UnavailableNotice is { } notice)
        {
            output.Warnings.Add(notice);
        }
    }

    private static async Task<int> WriteSingleTileAsync(SceneTileOutput output, CancellationToken cancellationToken)
    {
        output.Job.EnsureTileFits(
            SceneOutputProjection.TileBytes(output.Features, output.Rendering.Layout),
            new SceneOutputSize(Bytes: 0, Objects: 0));
        var glb = output.Rendering.BuildGlb(output.Features, output.ServerOptions.GeneratorTag, output.Warnings);
        await output.WriteAsync(SingleTileFileName, glb, cancellationToken).ConfigureAwait(false);

        var tileset = TilesetDocumentWriter.Build(
            output.Bounds,
            output.MinHeight,
            output.MaxHeight,
            output.GeometricError,
            tileContentUris: [SingleTileFileName],
            output.ServerOptions.GeneratorTag,
            output.StyleReference);
        await output.WriteAsync(TilesetFileName, TilesetDocumentWriter.Serialize(tileset), cancellationToken).ConfigureAwait(false);
        return 1;
    }

    private static async Task<int> WriteLodTilesetAsync(SceneTileOutput output, CancellationToken cancellationToken)
    {
        var serverOptions = output.ServerOptions;
        var lodOptions = new SceneLodOptions
        {
            MaxFeaturesPerTile = serverOptions.MaxFeaturesPerTile,
            MaxVerticesPerTile = output.Features[0].Geometry.Kind == SceneGeometryKind.Polygon
                ? I3sServingLimits.MaxMeshVertices
                : long.MaxValue,
            Extrusion = output.Rendering.Extrusion,
            MaxDepth = serverOptions.MaxLodDepth,
            InteriorSampleCount = serverOptions.InteriorSampleCount
        };

        var tree = SceneQuadtreePartitioner.Partition(output.Features, output.Bounds, output.GeometricError, lodOptions);

        // Pre-order walk: collect content-bearing nodes in a stable order so
        // both the uri assignment and the GLB write order are deterministic.
        var contentNodes = new List<SceneTileNode>(tree.ContentNodeCount);
        CollectContentNodes(tree.Root, contentNodes);

        var content = await WriteNodeTilesAsync(output, contentNodes, cancellationToken).ConfigureAwait(false);
        var tileset = TilesetDocumentWriter.BuildTree(tree, content, serverOptions.GeneratorTag, output.StyleReference);
        await output.WriteAsync(TilesetFileName, TilesetDocumentWriter.Serialize(tileset), cancellationToken).ConfigureAwait(false);
        return contentNodes.Count;
    }

    private static async Task<Dictionary<SceneTileNode, SceneTileContent>> WriteNodeTilesAsync(
        SceneTileOutput output,
        List<SceneTileNode> contentNodes,
        CancellationToken cancellationToken)
    {
        var content = new Dictionary<SceneTileNode, SceneTileContent>(contentNodes.Count);
        var stagedBytes = 0L;
        for (var i = 0; i < contentNodes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = contentNodes[i];
            output.Job.EnsureTileFits(
                SceneOutputProjection.TileBytes(node.Features, output.Rendering.Layout),
                new SceneOutputSize(stagedBytes, i));
            var glb = output.Rendering.BuildGlb(node.Features, output.ServerOptions.GeneratorTag, output.Warnings);

            stagedBytes += glb.LongLength;
            output.Job.EnsureOutputFits(new SceneOutputSize(stagedBytes, i + 1));

            var uri = string.Create(CultureInfo.InvariantCulture, $"tile_{i:0000}.glb");
            await output.WriteAsync(uri, glb, cancellationToken).ConfigureAwait(false);

            var (nodeMin, nodeMax) = ComputeNodeHeightExtent(node.Features, output.Rendering.Extrusion);
            content[node] = new SceneTileContent(uri, nodeMin, nodeMax);
        }

        return content;
    }
}

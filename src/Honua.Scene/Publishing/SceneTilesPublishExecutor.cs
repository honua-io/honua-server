// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Core.Features.Scene;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Core.Features.Security.Domain;
using Honua.Scene.Assets;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Scene;

internal sealed partial class SceneTilesPublishExecutor : IPublishExecutor
{
    internal const string TargetConfigSceneId = "sceneId";
    internal const string TargetConfigDisplayName = "displayName";
    internal const string TargetConfigDescription = "description";
    internal const string TargetConfigIncludeAttributes = "includeAttributes";
    internal const string TargetConfigMaxFeatureCount = "maxFeatureCount";
    internal const string TargetConfigCacheMaxAge = "cacheMaxAgeSeconds";
    internal const string TargetConfigCreatedBy = "createdBy";
    internal const string TargetConfigEditionGate = "editionGate";
    internal const string TargetConfigVerticalUnit = "verticalUnit";

    private readonly ISceneFeatureSource _featureSource;
    private readonly ISceneRegistrationService? _registration;
    private readonly IMetadataV2GraphProvider _metadataProvider;
    private readonly IHostEnvironment _environment;
    private readonly IOptions<SceneGenerationServerOptions> _options;
    private readonly ILogger<SceneTilesPublishExecutor> _logger;
    private readonly IServiceProvider _services;
    private readonly ICloudFileStorage? _storage;
    private readonly SceneJobBudget _budget;

    public SceneTilesPublishExecutor(
        ISceneFeatureSource featureSource,
        IMetadataV2GraphProvider metadataProvider,
        IHostEnvironment environment,
        IOptions<SceneGenerationServerOptions> options,
        ILogger<SceneTilesPublishExecutor> logger,
        SceneJobBudget budget,
        IServiceProvider services,
        ISceneRegistrationService? registration = null,
        ICloudFileStorage? storage = null)
    {
        _featureSource = featureSource ?? throw new ArgumentNullException(nameof(featureSource));
        _metadataProvider = metadataProvider ?? throw new ArgumentNullException(nameof(metadataProvider));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _registration = registration;
        _storage = storage;
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
    }

    public async Task<PublishedServiceRecord> ExecuteAsync(
        PublishIntent intent,
        CancellationToken cancellationToken = default)
    {
        var outcome = await RunDirectAsync(intent, cancellationToken).ConfigureAwait(false);
        var record = PublishedServiceRecord.CreateFromIntent(
            serviceId: $"scene:{outcome.Result.SceneId}",
            intent: intent,
            endpoint: Honua.Scene.SceneUrls.TilesetRelativePath(outcome.Result.SceneId));
        return record with { Warnings = outcome.Result.Warnings };
    }

    internal Task<SceneGenerationOutcome> RunDirectAsync(
        PublishIntent intent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        return _budget.RunAsync(
            new SceneJobSource(SceneSourceKind.FeatureLayer, Bytes: 0),
            (job, token) => GenerateAsync(intent, job, token),
            cancellationToken);
    }

    private async Task<SceneGenerationOutcome> GenerateAsync(
        PublishIntent intent,
        SceneJobLease job,
        CancellationToken cancellationToken)
    {
        if (intent.SourceKind != PublishSourceKind.FeatureLayer)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: SourceKind must be FeatureLayer for scene generation.");
        }

        if (intent.TargetKind != PublishTargetKind.SceneService)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: TargetKind must be SceneService for scene generation.");
        }

        var serverOptions = _options.Value;
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.TileGeneration,
            ActivityKind.Internal);
        activity?.SetTag("honua.scene.intent_id", intent.IntentId);
        activity?.SetTag("honua.scene.source_id", intent.SourceId);

        SceneGenerationLog.Started(_logger, intent.IntentId, intent.SourceId);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            var generationOptions = ParseGenerationOptions(intent, serverOptions);
            var includeAttributes = generationOptions.IncludeAttributes;
            var maxFeatures = Math.Min(
                generationOptions.MaxFeatureCount,
                serverOptions.MaxFeatureCount);

            // Validate registry-bound option fields before doing any I/O. The
            // manual scene-dataset endpoint runs the same validators; mirroring
            // them here ensures a generation request fails fast with a 400 and
            // never writes a partial directory when limits are exceeded.
            ValidateRegistryBoundOptions(intent, generationOptions);

            if (!int.TryParse(intent.SourceId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.LayerNotFound}: SourceId '{intent.SourceId}' is not a valid layer id.");
            }

            var (source, parentServicePolicies) = await ResolveSourceLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
            var resource = source.Resource;
            activity?.SetTag(HonuaTelemetry.Tags.LayerId, source.StorageLayerId);

            await RefuseReaderSpecificPoliciesAsync(resource, cancellationToken).ConfigureAwait(false);

            if (resource.ReadSrid() is not > 0)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.LayerCrsUnknown}: Layer {layerId} has no resolvable spatial reference.");
            }

            // Resolve and validate sceneId / displayName / preflight conflict
            // BEFORE streaming features. An invalid sceneId or duplicate
            // registration would otherwise drag a full 50k-feature page
            // through PostGIS only to fail with 400/409 — wasted DB work, and
            // worse, the project rule is to reject identifiers before any
            // provider call. The bounds-dependent extrusion math still runs
            // after collection because it needs per-feature Z values.
            var sceneId = ResolveSceneId(intent, resource);
            var displayName = ResolveDisplayName(intent, resource, sceneId);
            ValidateDisplayName(displayName);
            var description = TryGetTargetConfig(intent, TargetConfigDescription);
            var editionGate = TryGetTargetConfig(intent, TargetConfigEditionGate);

            // Preflight registry lookup so a duplicate sceneId returns 409 BEFORE
            // we create any directory or stream a single feature. The registry
            // INSERT below remains the canonical collision authority; this
            // preflight closes the practical overwrite window for sequential
            // publishes against the same id.
            await PreflightSceneRegistrationConflictAsync(sceneId, cancellationToken).ConfigureAwait(false);

            var extrusion = generationOptions.ExtrusionOverride ?? resource.Extrusion;
            var operandKinds = SymbologyOperandKinds(resource);
            var symbology = KeepApplicableRules(resource.Symbology3D, operandKinds);
            var renderingFields = ResolveRenderingFields(resource, extrusion);
            var attributeSchemas = BuildAttributeSchemas(resource, includeAttributes);
            var collected = await CollectFeaturesAsync(
                source,
                generationOptions with
                {
                    MaxFeatureCount = maxFeatures,
                    ExtrusionOverride = extrusion,
                    IncludeAttributes = includeAttributes.Count == 0 ? [] : [.. includeAttributes, .. renderingFields]
                },
                job,
                cancellationToken).ConfigureAwait(false);

            collected.WarnAboutSkippedRules((resource.Symbology3D?.Rules.Count ?? 0) - (symbology?.Rules.Count ?? 0));

            var bounds = collected.Bounds;
            var minHeight = collected.MinHeight;
            var maxHeight = collected.MaxHeight;

            // Extrusion only affects polygon GLB output; for points and
            // linestrings the writer keeps the source vertex Z untouched.
            var firstKind = collected.Features[0].Geometry.Kind;
            var extrusionAffectsGlb = extrusion is not null && firstKind == SceneGeometryKind.Polygon;

            if (extrusionAffectsGlb)
            {
                // The GLB writer overrides vertex Z with baseHeight on the
                // bottom face and baseHeight + extrusionHeight on the top
                // face. The bounding region must enclose both faces. The
                // extrusion height value is signed: AEC and infrastructure
                // workflows use negative values for downward extrusions
                // (basements, underground utilities), so the prism's "top"
                // face can be below its "base". Take min/max over BOTH
                // baseHeight and topZ per feature; using topZ alone for max
                // and baseHeight alone for min would underestimate the
                // region for downward extrusions and let CesiumJS cull the
                // tile prematurely.
                var extrusionMaxZ = double.NegativeInfinity;
                var extrusionMinZ = double.PositiveInfinity;
                collected.WarnAboutUnusableHeights(extrusion!);
                foreach (var feature in collected.Features)
                {
                    var baseHeight = SceneExtrusionResolver.ResolveBaseHeightMeters(feature, extrusion!);
                    var topZ = baseHeight + SceneExtrusionResolver.ResolveTopHeightMeters(feature, extrusion!);
                    var featureMin = Math.Min(baseHeight, topZ);
                    var featureMax = Math.Max(baseHeight, topZ);
                    if (featureMax > extrusionMaxZ) extrusionMaxZ = featureMax;
                    if (featureMin < extrusionMinZ) extrusionMinZ = featureMin;
                }
                minHeight = extrusionMinZ;
                maxHeight = extrusionMaxZ;
            }
            else if (!collected.SawAnyHeight)
            {
                collected.Warnings.Add("Layer has no Z values and no extrusion configured; output is flat at Z=0.");
                minHeight = 0.0;
                maxHeight = 0.0;
            }

            if (double.IsPositiveInfinity(minHeight)) minHeight = 0.0;
            if (double.IsNegativeInfinity(maxHeight)) maxHeight = 0.0;

            // Stage outputs under an intent-scoped directory so concurrent
            // publishes that pass the preflight (same sceneId, both running
            // before either reaches RegisterAsync) cannot overwrite each
            // other's final-path bytes. We register first — that INSERT is the
            // single canonical collision authority — and only promote the
            // winning staging directory to its final location after the
            // registry record is durable.
            var outputDirectory = ResolveOutputDirectory(serverOptions, sceneId);
            var stagingDirectory = ResolveStagingDirectory(serverOptions, intent.IntentId);
            try
            {
                SceneOutputGuard.Run(() => Directory.CreateDirectory(stagingDirectory));

                // Resolve attribute-driven 3D symbology per feature (when a
                // layer declares it) so the GLB carries baked color/opacity and
                // the tileset advertises the matching style-metadata contract.
                // Resolution is parallel to collected.Features and is null when
                // the layer has no symbology (legacy white-material output).
                var perFeatureSymbology = ResolvePerFeatureSymbology(symbology, operandKinds, collected.Features);

                // Emit the style-metadata contract sidecar and advertise it from
                // the tileset's extras so the JS client can apply the
                // attribute-driven 3D Tiles Styling expressions at runtime. The
                // sidecar is shared across all tiles in an LOD hierarchy.
                TilesetStyleReference? styleReference = null;
                var unpublishedRuleFields = FindUnpublishedRuleFields(symbology, attributeSchemas);
                if (unpublishedRuleFields.Count > 0)
                {
                    collected.Warnings.Add(
                        $"Symbology uses field(s) left out of includeAttributes ({string.Join(", ", unpublishedRuleFields)}); " +
                        "colors are baked into the tiles and no style sidecar is written.");
                }
                else if (symbology is not null)
                {
                    var styleSpec = TileStyleSpecWriter.Build(symbology, attributeSchemas);
                    var styleBytes = TileStyleSpecWriter.Serialize(styleSpec);
                    // Safe: TileStyleSpecDefaults.FileName is a compile-time constant
                    // ("style.json"), never externally supplied, so it can never be rooted.
                    await SceneOutputGuard.RunAsync(() => File.WriteAllBytesAsync(
                        Path.Join(stagingDirectory, TileStyleSpecDefaults.FileName),
                        styleBytes,
                        cancellationToken)).ConfigureAwait(false);
                    styleReference = new TilesetStyleReference
                    {
                        Encoding = TileStyleSpecDefaults.Encoding,
                        Version = TileStyleSpecDefaults.Version,
                        Uri = TileStyleSpecDefaults.FileName
                    };
                }

                var geometricError = ComputeGeometricError(bounds, minHeight, maxHeight);

                // Choose single-tile (byte-stable v1 layout) or quadtree LOD
                // partitioning. The LOD path activates once the dataset
                // crosses the configured threshold so existing small/medium
                // datasets keep their deterministic single-tile output.
                int tileCount;
                if (collected.Features.Count >= serverOptions.LodFeatureThreshold)
                {
                    tileCount = await WriteLodTilesetAsync(
                        collected.Features,
                        attributeSchemas,
                        extrusion,
                        symbology,
                        operandKinds,
                        bounds,
                        geometricError,
                        serverOptions,
                        styleReference,
                        stagingDirectory,
                        collected.Warnings,
                        job,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    job.EnsureTileFits(
                        SceneOutputProjection.TileBytes(collected.Features, extrusion, withColors: symbology is not null),
                        new SceneOutputSize(Bytes: 0, Objects: 0));
                    var glb = GeometryTileBuilder.BuildGlb(
                        collected.Features,
                        attributeSchemas,
                        extrusion,
                        serverOptions.GeneratorTag,
                        collected.Warnings,
                        perFeatureSymbology);

                    var tileFileName = "tile_0000.glb";
                    // Safe: tileFileName and "tileset.json" below are hardcoded literals,
                    // never externally supplied, so neither combine can be rooted.
                    await SceneOutputGuard.RunAsync(() => File.WriteAllBytesAsync(
                        Path.Join(stagingDirectory, tileFileName),
                        glb,
                        cancellationToken)).ConfigureAwait(false);

                    var tileset = TilesetDocumentWriter.Build(
                        bounds,
                        minHeight,
                        maxHeight,
                        geometricError,
                        tileContentUris: [tileFileName],
                        serverOptions.GeneratorTag,
                        styleReference);
                    var tilesetBytes = TilesetDocumentWriter.Serialize(tileset);
                    await SceneOutputGuard.RunAsync(() => File.WriteAllBytesAsync(
                        Path.Join(stagingDirectory, "tileset.json"),
                        tilesetBytes,
                        cancellationToken)).ConfigureAwait(false);
                    tileCount = 1;
                }

                // Replicate the fully-staged tileset tree to the shared object
                // store BEFORE registering so the recorded storage prefix always
                // implies the bytes exist (ADR-0060). The dataset id is
                // minted at admission so the local hydration marker, the job ledger
                // and the durable registry row agree on the content version. When no object store
                // is available the prefix is null and the scene stays node-local
                // (legacy behaviour).
                var storagePrefix = await SceneAssetStorageUploader.UploadTreeAsync(
                    new SceneAssetUpload(_storage, stagingDirectory, outputDirectory, sceneId), job, cancellationToken).ConfigureAwait(false);
                if (storagePrefix is not null)
                {
                    await SceneOutputGuard.RunAsync(() => SceneAssetHydration.WriteMarkerAsync(
                        stagingDirectory,
                        SceneAssetHydration.BuildToken(job.DatasetId, storagePrefix),
                        cancellationToken)).ConfigureAwait(false);
                }

                var registeredDatasetId = await TryRegisterSceneAsync(
                    job.DatasetId,
                    sceneId,
                    displayName,
                    description,
                    outputDirectory,
                    storagePrefix,
                    ScenePublishHelper.ToExtent(bounds, minHeight, maxHeight),
                    generationOptions.CacheMaxAgeSeconds,
                    editionGate,
                    resource.AccessPolicy,
                    parentServicePolicies,
                    createdBy: TryGetTargetConfig(intent, TargetConfigCreatedBy) ?? "publisher",
                    cancellationToken).ConfigureAwait(false);

                // Registration succeeded — promote staging to the final scene
                // path. Directory.Move is atomic on the same filesystem, so any
                // reader that observes the directory observes the final byte
                // image. If the final path already holds detritus from a prior
                // partial run, clear it before the rename — registration was
                // the canonical authority, and the registry now points at this
                // generation. If promotion fails (permission denied, disk
                // full, stale-dir delete fails) we MUST deactivate the
                // already-inserted registry record so the serving path does
                // not resolve a record whose AssetRoot has no bytes.
                try
                {
                    SceneOutputGuard.Run(() => PromoteStagingToFinal(stagingDirectory, outputDirectory));
                }
                catch
                {
                    if (registeredDatasetId is { } datasetId)
                    {
                        await CompensateRegistrationAsync(datasetId, sceneId).ConfigureAwait(false);
                    }
                    throw;
                }

                stopwatch.Stop();
                activity?.SetTag(HonuaTelemetry.Tags.FeatureCount, collected.Features.Count);
                activity?.SetTag("honua.scene.tile_count", tileCount);
                activity?.SetTag("honua.scene.id", sceneId);
                SceneGenerationLog.Completed(_logger, intent.IntentId, sceneId, collected.Features.Count, stopwatch.ElapsedMilliseconds);

                foreach (var warning in collected.Warnings)
                {
                    SceneGenerationLog.Warning(_logger, intent.IntentId, warning);
                }

                var summary = new SceneGenerationSummary
                {
                    FeatureCount = collected.Features.Count,
                    TileCount = tileCount,
                    BoundingRegionDegrees = bounds,
                    GeometricError = geometricError,
                    Warnings = collected.Warnings.AsReadOnly()
                };

                return new SceneGenerationOutcome
                {
                    Result = new SceneGenerationResult
                    {
                        SceneId = sceneId,
                        AssetRoot = outputDirectory,
                        Summary = summary,
                        Warnings = collected.Warnings.AsReadOnly()
                    }
                };
            }
            finally
            {
                // A promoted scene has already moved out of this directory.
                TryDeleteStaging(stagingDirectory);
            }
        }
        catch (ValidationException vex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, vex.Message);
            SceneGenerationLog.Failed(_logger, intent.IntentId, intent.SourceId, vex.Message);
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SceneLimitExceededException)
        {
            throw;
        }
        // Intentionally generic: this is the top-level scene-generation job boundary.
        // ValidationException and cancellation are already handled above; any other
        // failure is logged here. Unwritable local output and object-store permission
        // refusals keep their operator-facing classification; remaining failures become
        // ServiceUnavailableException.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.GetType().Name);
            // Use a dedicated event id with an Exception parameter so the
            // server log captures the full stack trace and message; the
            // existing 8412 Failed event takes a string reason and would
            // otherwise drop everything except the exception type name.
            SceneGenerationLog.FailedUnexpected(_logger, intent.IntentId, intent.SourceId, ex);
            if (ex is SceneOutputUnwritableException)
            {
                throw;
            }
            // Preserve the inner exception on the wrapping
            // ServiceUnavailableException so any catch site that inspects
            // .InnerException (or just calls ToString) still sees the
            // diagnostic detail; the endpoint sanitizes the response body.
            throw new ServiceUnavailableException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: Scene generation failed; see server logs for diagnostic detail.",
                ex);
        }
    }

    private static async Task<int> WriteLodTilesetAsync(
        IReadOnlyList<SceneFeature> features,
        IReadOnlyList<SceneAttributeSchema> attributeSchemas,
        MetadataV2ExtrusionInfo? extrusion,
        Symbology3D? symbology,
        IReadOnlyDictionary<string, Symbology3DOperandKind> operandKinds,
        double[] bounds,
        double rootGeometricError,
        SceneGenerationServerOptions serverOptions,
        TilesetStyleReference? styleReference,
        string stagingDirectory,
        List<string> warnings,
        SceneJobLease job,
        CancellationToken cancellationToken)
    {
        var lodOptions = new SceneLodOptions
        {
            MaxFeaturesPerTile = serverOptions.MaxFeaturesPerTile,
            MaxDepth = serverOptions.MaxLodDepth,
            InteriorSampleCount = serverOptions.InteriorSampleCount
        };

        var tree = SceneQuadtreePartitioner.Partition(features, bounds, rootGeometricError, lodOptions);

        // Pre-order walk: collect content-bearing nodes in a stable order so
        // both the uri assignment and the GLB write order are deterministic.
        var contentNodes = new List<SceneTileNode>(tree.ContentNodeCount);
        CollectContentNodes(tree.Root, contentNodes);

        var content = new Dictionary<SceneTileNode, SceneTileContent>(contentNodes.Count);
        var stagedBytes = 0L;
        for (var i = 0; i < contentNodes.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var node = contentNodes[i];
            job.EnsureTileFits(
                SceneOutputProjection.TileBytes(node.Features, extrusion, withColors: symbology is not null),
                new SceneOutputSize(stagedBytes, i));
            var perFeatureSymbology = ResolvePerFeatureSymbology(symbology, operandKinds, node.Features);
            var glb = GeometryTileBuilder.BuildGlb(
                node.Features,
                attributeSchemas,
                extrusion,
                serverOptions.GeneratorTag,
                warnings,
                perFeatureSymbology);

            stagedBytes += glb.LongLength;
            job.EnsureOutputFits(new SceneOutputSize(stagedBytes, i + 1));

            var uri = string.Create(
                CultureInfo.InvariantCulture,
                $"tile_{i:0000}.glb");
            // Safe: uri is a deterministic "tile_NNNN.glb" name built from the loop
            // index above, never from external/dataset-controlled content.
            await SceneOutputGuard.RunAsync(() => File.WriteAllBytesAsync(
                Path.Join(stagingDirectory, uri),
                glb,
                cancellationToken)).ConfigureAwait(false);

            var (nodeMin, nodeMax) = ComputeNodeHeightExtent(node.Features, extrusion);
            content[node] = new SceneTileContent(uri, nodeMin, nodeMax);
        }

        var tileset = TilesetDocumentWriter.BuildTree(
            tree,
            content,
            serverOptions.GeneratorTag,
            styleReference);
        var tilesetBytes = TilesetDocumentWriter.Serialize(tileset);
        // Safe: "tileset.json" is a hardcoded literal, never externally supplied.
        await SceneOutputGuard.RunAsync(() => File.WriteAllBytesAsync(
            Path.Join(stagingDirectory, "tileset.json"),
            tilesetBytes,
            cancellationToken)).ConfigureAwait(false);

        return contentNodes.Count;
    }

    private static void CollectContentNodes(SceneTileNode node, List<SceneTileNode> sink)
    {
        // Only emit content for nodes that will actually produce renderable
        // vertices. A quadtree leaf can hold a spatial cluster of features that
        // are ALL degenerate (e.g. single-vertex linestrings or empty points)
        // even when the layer as a whole has valid geometry elsewhere; the
        // layer-level guard in CollectFeaturesAsync only proves >=1 non-degenerate
        // feature in the whole layer, not per-leaf. Routing such a leaf into
        // GeometryTileBuilder.BuildGlb would throw "No vertices produced for tile"
        // and abort the entire generation run, so drop the node here using the
        // same per-kind threshold the builder applies internally.
        if (NodeWillProduceVertices(node.Features))
        {
            sink.Add(node);
        }
        foreach (var child in node.Children)
        {
            CollectContentNodes(child, sink);
        }
    }

    private static bool NodeWillProduceVertices(IReadOnlyList<SceneFeature> features)
    {
        for (var i = 0; i < features.Count; i++)
        {
            if (WillProduceVertices(features[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static (double Min, double Max) ComputeNodeHeightExtent(
        IReadOnlyList<SceneFeature> features,
        MetadataV2ExtrusionInfo? extrusion)
    {
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;
        var sawAny = false;

        foreach (var feature in features)
        {
            if (extrusion is not null && feature.Geometry.Kind == SceneGeometryKind.Polygon)
            {
                var baseHeight = SceneExtrusionResolver.ResolveBaseHeightMeters(feature, extrusion);
                var topZ = baseHeight + SceneExtrusionResolver.ResolveTopHeightMeters(feature, extrusion);
                var fMin = Math.Min(baseHeight, topZ);
                var fMax = Math.Max(baseHeight, topZ);
                if (fMax > max) max = fMax;
                if (fMin < min) min = fMin;
                sawAny = true;
                continue;
            }

            foreach (var z in feature.Geometry.Vertices
                         .Where(vertex => vertex.Height.HasValue)
                         .Select(vertex => vertex.Height!.Value))
            {
                sawAny = true;
                if (z < min) min = z;
                if (z > max) max = z;
            }
        }

        if (!sawAny)
        {
            return (0.0, 0.0);
        }
        if (double.IsPositiveInfinity(min)) min = 0.0;
        if (double.IsNegativeInfinity(max)) max = 0.0;
        return (min, max);
    }

    private async Task<CollectedFeatures> CollectFeaturesAsync(
        SceneSourceLayer source,
        SceneGenerationOptions options,
        SceneJobLease job,
        CancellationToken cancellationToken)
    {
        var collected = new CollectedFeatures();
        SceneGeometryKind? expectedKind = null;
        var nonDegenerateCount = 0;
        var maxFeatures = options.MaxFeatureCount;

        // Input vertices bound the memory the collected features hold. The output the builder will emit
        // (an extruded ring of n vertices becomes 12n - 12) is projected separately and refused against the
        // job's output budget before any tile buffer is allocated.
        var totalVertexCount = 0L;
        const long MaxTotalVertices = 50_000_000L;
        var projectedOutputBytes = 0L;

        await foreach (var streamedFeature in _featureSource
            .StreamAsync(source, options.IncludeAttributes, cancellationToken)
            .ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var feature = SceneVertexHeightConverter.ToMeters(streamedFeature, options.VerticalUnit);
            if (collected.Features.Count >= maxFeatures)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.FeatureLimitExceeded}: Layer {source.StorageLayerId} exceeds the {maxFeatures}-feature v1 limit.");
            }

            if (!IsSupportedKind(feature.Geometry.Kind))
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.UnsupportedGeometryType}: Geometry kind '{feature.Geometry.Kind}' is not supported in v1.");
            }

            // GeometryTileBuilder.BuildGlb requires every feature in a tile to
            // share a single SceneGeometryKind. The mixed-kind invariant is
            // enforced here so callers see SCENE_UNSUPPORTED_GEOMETRY_TYPE / 400
            // instead of the catch-all 503 wrapping an ArgumentException from
            // the build phase.
            if (expectedKind is null)
            {
                expectedKind = feature.Geometry.Kind;
            }
            else if (feature.Geometry.Kind != expectedKind.Value)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.UnsupportedGeometryType}: Layer {source.StorageLayerId} mixes geometry kinds " +
                    $"('{expectedKind.Value}' and '{feature.Geometry.Kind}'); v1 requires a single kind per layer.");
            }

            if (WillProduceVertices(feature))
            {
                nonDegenerateCount++;
            }

            totalVertexCount += feature.Geometry.Vertices.Count;
            if (totalVertexCount > MaxTotalVertices)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.FeatureLimitExceeded}: Layer {source.StorageLayerId} exceeds the {MaxTotalVertices:N0}-vertex v1 limit; " +
                    "reduce feature count or simplify geometry before publishing.");
            }

            projectedOutputBytes += SceneOutputProjection.FeatureBytes(feature, options.ExtrusionOverride);
            job.EnsureOutputFits(new SceneOutputSize(projectedOutputBytes, Objects: 0));
            collected.Add(feature);
        }

        if (collected.Features.Count == 0)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: Layer {source.StorageLayerId} contains no features to generate.");
        }

        // GeometryTileBuilder.BuildGlb throws InvalidOperationException("No
        // vertices produced for tile.") when every feature is degenerate
        // (e.g. polygons collapse to <3 distinct ring vertices, lines have
        // <2 vertices). Pre-validate here so the failure surfaces as the
        // documented SCENE_OPTIONS_INVALID / 400 instead of a 503.
        if (nonDegenerateCount == 0)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: Layer {source.StorageLayerId} contains only degenerate features; " +
                "no feature has enough vertices to produce geometry.");
        }

        collected.WarnAboutHoles();
        return collected;
    }

    private static bool WillProduceVertices(SceneFeature feature)
    {
        var vertices = feature.Geometry.Vertices;
        var parts = feature.Geometry.Parts;
        return feature.Geometry.Kind switch
        {
            SceneGeometryKind.Point => vertices.Count >= 1,
            SceneGeometryKind.LineString => parts is { Count: > 0 }
                ? parts.Any(part => part.Count >= 2)
                : vertices.Count >= 2,
            SceneGeometryKind.Polygon => parts is { Count: > 0 }
                ? parts.Any(ring => CountDistinctRingVertices(ring) >= 3)
                : CountDistinctRingVertices(vertices) >= 3,
            _ => false
        };
    }

    private static int CountDistinctRingVertices(IReadOnlyList<SceneVertex> ring)
    {
        if (ring.Count < 3)
        {
            return ring.Count;
        }
        var first = ring[0];
        var last = ring[ring.Count - 1];
        if (SceneVertexCoordinates.IsRingClosingDuplicate(first, last))
        {
            return ring.Count - 1;
        }
        return ring.Count;
    }

    private static void ValidateRegistryBoundOptions(
        PublishIntent intent,
        SceneGenerationOptions options)
    {
        var cachePolicy = new SceneCachePolicy(options.CacheMaxAgeSeconds, NoStore: false);
        if (!SceneDatasetValidator.TryValidateCachePolicy(cachePolicy, out var cacheError))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: cacheMaxAgeSeconds is invalid: {cacheError}");
        }

        var editionGate = TryGetTargetConfig(intent, TargetConfigEditionGate);
        if (!SceneDatasetValidator.TryValidateEditionGate(editionGate, out var editionError))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: editionGate is invalid: {editionError}");
        }
    }

    private static void ValidateDisplayName(string displayName)
    {
        if (!SceneDatasetValidator.TryValidateName(displayName, out var error))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: displayName is invalid: {error}");
        }
    }

    private async Task PreflightSceneRegistrationConflictAsync(string sceneId, CancellationToken cancellationToken)
    {
        if (_registration is null)
        {
            return;
        }
        var existing = await _registration.GetBySceneIdAsync(sceneId, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.SceneRegistrationConflict}: A scene dataset with id '{sceneId}' already exists.");
        }
    }

    private static SceneGenerationOptions ParseGenerationOptions(
        PublishIntent intent,
        SceneGenerationServerOptions serverOptions)
    {
        var include = TryGetTargetConfig(intent, TargetConfigIncludeAttributes);
        var includeList = string.IsNullOrEmpty(include)
            ? Array.Empty<string>()
            : include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var maxText = TryGetTargetConfig(intent, TargetConfigMaxFeatureCount);
        var maxFeatures = serverOptions.MaxFeatureCount;
        if (!string.IsNullOrEmpty(maxText))
        {
            // An explicit value that does not parse, is non-positive, or
            // exceeds reasonable bounds must surface as SCENE_OPTIONS_INVALID
            // rather than silently fall back to the server default — the
            // caller asked for a specific cap and getting the server cap
            // instead would produce a tileset that does not honor the
            // request contract.
            if (!int.TryParse(maxText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMax)
                || parsedMax <= 0)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.OptionsInvalid}: maxFeatureCount must be a positive integer.");
            }
            maxFeatures = Math.Min(parsedMax, serverOptions.MaxFeatureCount);
        }

        var cacheText = TryGetTargetConfig(intent, TargetConfigCacheMaxAge);
        var cacheMaxAge = 3600;
        if (!string.IsNullOrEmpty(cacheText))
        {
            // The docs bound cacheMaxAgeSeconds to [0, 86400] and require
            // SCENE_OPTIONS_INVALID for invalid values. Reject the parse/negative case here so
            // the contract holds; SceneDatasetValidator continues to enforce
            // the upper bound after a successful parse.
            if (!int.TryParse(cacheText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCache)
                || parsedCache < 0)
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.OptionsInvalid}: cacheMaxAgeSeconds must be a non-negative integer.");
            }
            cacheMaxAge = parsedCache;
        }

        var verticalUnitText = TryGetTargetConfig(intent, TargetConfigVerticalUnit);
        if (!MetadataV2VerticalUnits.TryNormalize(verticalUnitText, out var verticalUnit))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: verticalUnit must be '{MetadataV2VerticalUnits.Meters}', " +
                $"'{MetadataV2VerticalUnits.Feet}' or '{MetadataV2VerticalUnits.UsSurveyFeet}'.");
        }

        return new SceneGenerationOptions
        {
            IncludeAttributes = includeList,
            MaxFeatureCount = maxFeatures,
            CacheMaxAgeSeconds = cacheMaxAge,
            VerticalUnit = verticalUnit
        };
    }

    private static ResolvedSymbology[]? ResolvePerFeatureSymbology(
        Symbology3D? symbology,
        IReadOnlyDictionary<string, Symbology3DOperandKind> operandKinds,
        IReadOnlyList<SceneFeature> features)
    {
        if (symbology is null)
        {
            return null;
        }

        var resolved = new ResolvedSymbology[features.Count];
        for (var i = 0; i < features.Count; i++)
        {
            resolved[i] = Symbology3DResolver.Resolve(symbology, features[i].Attributes, operandKinds);
        }
        return resolved;
    }

    private static List<SceneAttributeSchema> BuildAttributeSchemas(
        MetadataV2Object resource,
        IReadOnlyList<string> includeAttributes)
    {
        var allow = includeAttributes.Count == 0
            ? null
            : new HashSet<string>(includeAttributes, StringComparer.OrdinalIgnoreCase);

        var schemas = new List<SceneAttributeSchema>();
        // SanitizePropertyId collapses any non-alphanumeric character to '_',
        // so source field names like "a-b" and "a_b" both sanitize to "a_b"
        // and would collide in the EXT_structural_metadata schema (the
        // second column would shadow the first in the JSON dictionary).
        // De-duplicate deterministically by appending "_2", "_3", ... in
        // declaration order so the layout stays byte-identical across runs.
        var seenPropertyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in resource.SchemaFields)
        {
            if (!field.IsSceneAttribute())
            {
                continue;
            }

            if (allow is not null && !allow.Contains(field.Name))
            {
                continue;
            }

            var (schemaType, componentType) = MapFieldType(field.Type);
            var basePropertyId = SanitizePropertyId(field.Name);
            var propertyId = basePropertyId;
            var suffix = 2;
            while (!seenPropertyIds.Add(propertyId))
            {
                propertyId = basePropertyId + "_" + suffix.ToString(CultureInfo.InvariantCulture);
                suffix++;
            }

            schemas.Add(new SceneAttributeSchema
            {
                PropertyId = propertyId,
                FieldName = field.Name,
                SchemaType = schemaType,
                SchemaComponentType = componentType
            });
        }
        return schemas;
    }

    private static (string Schema, string Component) MapFieldType(MetadataV2FieldType fieldType) => fieldType switch
    {
        MetadataV2FieldType.Integer => ("SCALAR", "INT32"),
        MetadataV2FieldType.BigInteger => ("SCALAR", "INT64"),
        MetadataV2FieldType.Double => ("SCALAR", "FLOAT64"),
        MetadataV2FieldType.Float => ("SCALAR", "FLOAT32"),
        MetadataV2FieldType.String => ("STRING", string.Empty),
        _ => throw new ArgumentOutOfRangeException(nameof(fieldType), fieldType, "Scenes do not carry this field type.")
    };

    private async Task<(SceneSourceLayer Source, IReadOnlyList<AccessPolicy?> ParentServicePolicies)> ResolveSourceLayerAsync(
        int layerId,
        CancellationToken cancellationToken)
    {
        var snapshot = await _metadataProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.Index.ResourcesByStorageLayerId.TryGetValue(layerId, out var resource))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.LayerNotFound}: Layer {layerId} not found.");
        }

        var parentPolicies = new List<AccessPolicy?>();
        foreach (var publication in snapshot.Index.PublicationsByResource[resource.Metadata.Id])
        {
            if (snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service))
            {
                parentPolicies.Add(service.AccessPolicy);
            }
        }

        var binding = snapshot.ResolveStorageBinding(resource);
        var source = new SceneSourceLayer(resource, binding?.StorageLayerId ?? layerId)
        {
            StorageBinding = binding,
            Snapshot = snapshot
        };
        return (source, parentPolicies);
    }

    private static string SanitizePropertyId(string name)
    {
        var span = name.AsSpan();
        Span<char> buffer = stackalloc char[span.Length];
        for (var i = 0; i < span.Length; i++)
        {
            var c = span[i];
            buffer[i] = char.IsLetterOrDigit(c) || c == '_' ? c : '_';
        }
        var sanitized = new string(buffer);
        if (sanitized.Length == 0 || char.IsDigit(sanitized[0]))
        {
            sanitized = "_" + sanitized;
        }
        return sanitized;
    }

    private static bool IsSupportedKind(SceneGeometryKind kind)
        => kind is SceneGeometryKind.Point or SceneGeometryKind.LineString or SceneGeometryKind.Polygon;

    private static string ResolveSceneId(PublishIntent intent, MetadataV2Object resource)
    {
        var explicitId = TryGetTargetConfig(intent, TargetConfigSceneId);
        if (!string.IsNullOrEmpty(explicitId))
        {
            var normalized = explicitId.ToLowerInvariant();
            if (!SceneDatasetValidator.TryValidateSceneId(normalized, out var error))
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.OptionsInvalid}: sceneId is invalid: {error}");
            }
            return normalized;
        }

        var suffix = intent.IntentId.Length >= 8
            ? intent.IntentId[..8]
            : intent.IntentId;
        // Reserve room for the "-{suffix}" tail so the auto-generated id
        // satisfies the registry's MaxSceneIdLength budget.
        var slugBudget = SceneDatasetValidator.MaxSceneIdLength - 1 - suffix.Length;
        var slug = ScenePublishHelper.Slugify(resource.Metadata.Name, Math.Max(1, slugBudget));
        var candidate = $"{slug}-{suffix}".ToLowerInvariant();
        if (!SceneDatasetValidator.TryValidateSceneId(candidate, out var autoError))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: derived sceneId '{candidate}' is invalid: {autoError}. Supply an explicit sceneId.");
        }
        return candidate;
    }

    private static string ResolveDisplayName(PublishIntent intent, MetadataV2Object resource, string sceneId)
    {
        var name = TryGetTargetConfig(intent, TargetConfigDisplayName);
        if (!string.IsNullOrEmpty(name))
        {
            return name;
        }
        // The registry's name uniqueness constraint means defaulting to
        // resource name causes the second auto-generated scene from the same
        // layer to fail with a misleading id-conflict message (the conflict
        // is on name, not id). Suffix with the resolved sceneId so the
        // default is unique by construction; the operator can always
        // override via the displayName field.
        var layerName = FirstNonBlank(resource.Metadata.Title, resource.Metadata.Name) ?? "Scene";
        var suffix = $" ({sceneId})";
        var available = SceneDatasetValidator.MaxSceneNameLength - suffix.Length;
        if (available <= 0)
        {
            return sceneId;
        }
        if (layerName.Length > available)
        {
            layerName = layerName[..available];
        }
        return layerName + suffix;
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static string? TryGetTargetConfig(PublishIntent intent, string key)
        => intent.TargetConfig.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value)
            ? value
            : null;

    private string ResolveOutputDirectory(SceneGenerationServerOptions serverOptions, string sceneId)
        => SceneTilesetStaging.ResolveOutputDirectory(_environment.ContentRootPath, serverOptions.OutputRoot, sceneId);

    private string ResolveStagingDirectory(SceneGenerationServerOptions serverOptions, string intentId)
        => SceneTilesetStaging.ResolveStagingDirectory(_environment.ContentRootPath, serverOptions.OutputRoot, intentId);

    private void PromoteStagingToFinal(string stagingDirectory, string finalDirectory)
        => SceneTilesetStaging.PromoteStagingToFinal(
            stagingDirectory,
            finalDirectory,
            // Detritus from a prior partial run that did not register; the
            // canonical registry now points at the staging contents, so the
            // stale path is cleared before the rename. Surface that as a warning.
            stale => SceneGenerationLog.PromotionOverwroteStaleFinalDir(_logger, stale));

    private void TryDeleteStaging(string stagingDirectory)
        => SceneTilesetStaging.TryDeleteStaging(
            stagingDirectory,
            ex => SceneGenerationLog.StagingCleanupFailed(_logger, stagingDirectory, ex));

    private async Task<Guid?> TryRegisterSceneAsync(
        Guid datasetId,
        string sceneId,
        string displayName,
        string? description,
        string outputDirectory,
        string? assetStoragePrefix,
        SceneExtent extent,
        int cacheMaxAgeSeconds,
        string? editionGate,
        AccessPolicy? layerAccessPolicy,
        IReadOnlyList<AccessPolicy?> parentServicePolicies,
        string createdBy,
        CancellationToken cancellationToken)
    {
        if (_registration is null)
        {
            return null;
        }

        // Carry the source resource's and publishing parent service's access policies
        // through to the registered scene so a tileset materialised from a protected
        // feature layer does not silently expose its geometry and attributes to the
        // anonymous serving path.
        var (isPublic, requiresAuth, allowedRoles) = ResolveSceneAccess(layerAccessPolicy, parentServicePolicies);

        var record = new SceneDatasetRecord
        {
            DatasetId = datasetId,
            Id = sceneId,
            Name = displayName,
            Description = description,
            AssetRoot = outputDirectory,
            AssetStoragePrefix = assetStoragePrefix,
            TilesetFileName = "tileset.json",
            DatasetType = SceneDatasetType.HostedTiles,
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Vector3D,
            Extent = extent,
            Crs = "EPSG:4979",
            CachePolicy = new SceneCachePolicy(cacheMaxAgeSeconds, NoStore: false),
            EditionGate = editionGate,
            RequiresAuth = requiresAuth,
            IsPublic = isPublic,
            AllowedRoles = allowedRoles,
            Status = SceneDatasetStatus.Active,
            ValidationMessage = null,
            Revision = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = createdBy,
            UpdatedAt = null
        };

        try
        {
            var saved = await _registration.RegisterAsync(record, cancellationToken).ConfigureAwait(false);
            // Implementations are free to overwrite the supplied DatasetId
            // (Postgres regenerates Guid.Empty); use the returned record's id
            // when present so a later compensation targets the durable row.
            return saved?.DatasetId is { } id && id != Guid.Empty ? id : record.DatasetId;
        }
        catch (SceneDatasetAlreadyExistsException ex)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.SceneRegistrationConflict}: A scene dataset with id '{sceneId}' or name '{displayName}' already exists.",
                ex);
        }
    }

    internal static (bool IsPublic, bool RequiresAuth, string[]? AllowedRoles) ResolveSceneAccess(
        AccessPolicy? layerAccessPolicy,
        IReadOnlyList<AccessPolicy?> parentServicePolicies)
    {
        if (AllowsAnonymousRead(layerAccessPolicy, parentServicePolicies))
        {
            return (IsPublic: true, RequiresAuth: false, AllowedRoles: null);
        }

        HashSet<string>? effectiveRoles = null;

        void Accumulate(AccessPolicy? policy)
        {
            if (policy is null || policy.AllowAnonymous)
            {
                return;
            }

            if (policy.AllowedRoles is { Length: > 0 } roles)
            {
                if (effectiveRoles is null)
                {
                    effectiveRoles = new HashSet<string>(roles, StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    effectiveRoles.IntersectWith(roles);
                }
            }
        }

        Accumulate(layerAccessPolicy);
        foreach (var servicePolicy in parentServicePolicies)
        {
            Accumulate(servicePolicy);
        }

        if (effectiveRoles is { Count: 0 })
        {
            throw new ValidationException(
                "Cannot publish scene because layer and parent service access policies have disjoint AllowedRoles.");
        }

        return (
            IsPublic: false,
            RequiresAuth: true,
            AllowedRoles: effectiveRoles is { Count: > 0 } ? effectiveRoles.ToArray() : null);
    }

    // AccessPolicyEvaluator's rule, applied through every service that publishes the layer: a declared
    // policy must allow anonymous reads, and where neither the layer nor the service declares one,
    // authentication is required.
    private static bool AllowsAnonymousRead(
        AccessPolicy? layerAccessPolicy,
        IReadOnlyList<AccessPolicy?> parentServicePolicies)
        => layerAccessPolicy is null
            ? parentServicePolicies.Count > 0
                && parentServicePolicies.All(static policy => policy is { AllowAnonymous: true })
            : layerAccessPolicy.AllowAnonymous
                && parentServicePolicies.All(static policy => policy is null or { AllowAnonymous: true });

    private async Task CompensateRegistrationAsync(Guid datasetId, string sceneId)
    {
        if (_registration is null)
        {
            return;
        }
        // Use CancellationToken.None so a cancelled request does not skip
        // compensation — once the row exists, leaving it Active points the
        // serving path at AssetRoot bytes that promotion never wrote.
        try
        {
            var deactivated = await _registration.DeactivateAsync(datasetId, CancellationToken.None).ConfigureAwait(false);
            SceneGenerationLog.RegistrationCompensated(_logger, sceneId, datasetId, deactivated);
        }
        // Publish-pipeline compensation boundary: this is a best-effort rollback of a
        // partially-completed publish, already logged below; any exception here must
        // not mask the original failure that triggered compensation.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SceneGenerationLog.RegistrationCompensationFailed(_logger, sceneId, datasetId, ex);
        }
    }

    private static double ComputeGeometricError(double[] bounds, double minHeight, double maxHeight)
        // GeodesicError supplies the partitioner's root LOD budget. Its positive floor
        // ensures that root and root-leaf tiles declare a non-zero geometric error.
        => GeodesicError.RootGeometricError(bounds, minHeight, maxHeight);

    private sealed class CollectedFeatures
    {
        public List<SceneFeature> Features { get; } = new();
        public List<string> Warnings { get; } = new();
        public double MinLon { get; set; } = double.PositiveInfinity;
        public double MinLat { get; set; } = double.PositiveInfinity;
        public double MaxLon { get; set; } = double.NegativeInfinity;
        public double MaxLat { get; set; } = double.NegativeInfinity;
        public double MinHeight { get; set; } = double.PositiveInfinity;
        public double MaxHeight { get; set; } = double.NegativeInfinity;
        public bool SawAnyHeight { get; set; }
        public double[] Bounds => [MinLon, MinLat, MaxLon, MaxLat];

        public void Add(SceneFeature feature)
        {
            foreach (var vertex in feature.Geometry.Vertices)
            {
                if (vertex.Longitude < MinLon) MinLon = vertex.Longitude;
                if (vertex.Latitude < MinLat) MinLat = vertex.Latitude;
                if (vertex.Longitude > MaxLon) MaxLon = vertex.Longitude;
                if (vertex.Latitude > MaxLat) MaxLat = vertex.Latitude;
                if (vertex.Height is { } z)
                {
                    SawAnyHeight = true;
                    if (z < MinHeight) MinHeight = z;
                    if (z > MaxHeight) MaxHeight = z;
                }
            }

            Features.Add(feature);
        }

        public void WarnAboutSkippedRules(int skippedRules)
        {
            if (skippedRules > 0)
            {
                Warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} 3D symbology rule(s) were skipped because an ordered comparison needs a numeric attribute and a finite number.",
                    skippedRules));
            }
        }

        public void WarnAboutUnusableHeights(MetadataV2ExtrusionInfo extrusion)
        {
            var unusable = Features.Count(feature => SceneExtrusionResolver.HasUnusableHeight(feature, extrusion));
            if (unusable > 0)
            {
                Warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} feature(s) have a non-finite extrusion height or one beyond {1:N0} m; the default height, or zero for a base height, was used instead.",
                    unusable,
                    MetadataV2ExtrusionValidator.MaxAbsoluteHeightMeters));
            }
        }

        public void WarnAboutHoles()
        {
            var featuresWithHoles = Features.Count(feature => feature.Geometry.InteriorRingCount > 0);
            if (featuresWithHoles > 0)
            {
                Warnings.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} polygon feature(s) have interior rings (holes); holes are not cut, so those footprints render filled.",
                    featuresWithHoles));
            }
        }
    }

    internal sealed class SceneGenerationOutcome
    {
        public SceneGenerationResult Result { get; init; } = new();
    }

    internal sealed class SceneGenerationResult
    {
        public string SceneId { get; init; } = string.Empty;
        public string AssetRoot { get; init; } = string.Empty;
        public SceneGenerationSummary Summary { get; init; } = new();
        public IReadOnlyList<string> Warnings { get; init; } = [];
    }

    internal static partial class SceneGenerationLog
    {
        [LoggerMessage(EventId = 8430, Level = LogLevel.Information,
            Message = "Scene generation started: intent {IntentId}, source {SourceId}")]
        public static partial void Started(ILogger logger, string intentId, string sourceId);

        [LoggerMessage(EventId = 8431, Level = LogLevel.Information,
            Message = "Scene generation completed: intent {IntentId}, scene {SceneId}, features {FeatureCount}, elapsed {ElapsedMs}ms")]
        public static partial void Completed(ILogger logger, string intentId, string sceneId, int featureCount, long elapsedMs);

        [LoggerMessage(EventId = 8432, Level = LogLevel.Warning,
            Message = "Scene generation failed: intent {IntentId}, source {SourceId}, reason {Reason}")]
        public static partial void Failed(ILogger logger, string intentId, string sourceId, string reason);

        [LoggerMessage(EventId = 8433, Level = LogLevel.Information,
            Message = "Scene generation warning: intent {IntentId}, message {Message}")]
        public static partial void Warning(ILogger logger, string intentId, string message);

        [LoggerMessage(EventId = 8434, Level = LogLevel.Warning,
            Message = "Scene generation overwrote stale final directory {FinalDirectory} during staging promotion; the registry record now points at the new bytes.")]
        public static partial void PromotionOverwroteStaleFinalDir(ILogger logger, string finalDirectory);

        [LoggerMessage(EventId = 8435, Level = LogLevel.Warning,
            Message = "Scene generation could not delete staging directory {StagingDirectory}; subsequent generations are unaffected but the directory may need a manual sweep.")]
        public static partial void StagingCleanupFailed(ILogger logger, string stagingDirectory, Exception exception);

        [LoggerMessage(EventId = 8436, Level = LogLevel.Warning,
            Message = "Scene generation deactivated registry record for scene {SceneId} ({DatasetId}) after staging promotion failed; deactivated={Deactivated}.")]
        public static partial void RegistrationCompensated(ILogger logger, string sceneId, Guid datasetId, bool deactivated);

        [LoggerMessage(EventId = 8437, Level = LogLevel.Error,
            Message = "Scene generation could not deactivate registry record for scene {SceneId} ({DatasetId}) after staging promotion failed; record remains Active and the operator must clean it up via the admin scene CRUD path.")]
        public static partial void RegistrationCompensationFailed(ILogger logger, string sceneId, Guid datasetId, Exception exception);

        [LoggerMessage(EventId = 8438, Level = LogLevel.Error,
            Message = "Scene generation failed unexpectedly: intent {IntentId}, source {SourceId}")]
        public static partial void FailedUnexpected(ILogger logger, string intentId, string sourceId, Exception exception);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Scene;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Bim;
using Honua.Core.Features.Scene.Domain;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Scene;

internal sealed partial class CityGmlScenePublishExecutor
{
    private readonly IHostEnvironment _environment;
    private readonly IOptions<SceneGenerationServerOptions> _options;
    private readonly ILogger<CityGmlScenePublishExecutor> _logger;
    private readonly ISceneRegistrationService? _registration;
    private readonly ICloudFileStorage? _storage;
    private readonly SceneJobBudget _budget;

    public CityGmlScenePublishExecutor(
        IHostEnvironment environment,
        IOptions<SceneGenerationServerOptions> options,
        ILogger<CityGmlScenePublishExecutor> logger,
        SceneJobBudget budget,
        ISceneRegistrationService? registration = null,
        ICloudFileStorage? storage = null)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _registration = registration;
        _storage = storage;
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
    }

    public Task<CityGmlSceneIngestOutcome> IngestAsync(
        CityGmlSceneIngestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Document);

        return _budget.RunAsync(
            new SceneJobSource(SceneSourceKind.CityGml, request.Document.LongLength),
            (job, token) => IngestAdmittedAsync(request, job, token),
            cancellationToken);
    }

    private async Task<CityGmlSceneIngestOutcome> IngestAdmittedAsync(
        CityGmlSceneIngestRequest request,
        SceneJobLease job,
        CancellationToken cancellationToken)
    {
        var serverOptions = _options.Value;
        var intentId = Guid.NewGuid().ToString("N");

        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            HonuaTelemetry.Activities.TileGeneration,
            ActivityKind.Internal);
        activity?.SetTag("honua.scene.intent_id", intentId);
        activity?.SetTag("honua.scene.source_kind", "citygml");

        CityGmlIngestLog.Started(_logger, intentId, request.Document.Length);
        var stopwatch = Stopwatch.StartNew();

        // 1. Parse + validate + tile before any I/O so a malformed document or unsupported
        //    CRS fails fast without creating a staging directory.
        var (model, transform, sceneId, displayName) = job.MeasureValidation(() =>
        {
            var parsedModel = CityGmlReader.Read(request.Document, cancellationToken);
            var geoTransform = BuildGeoTransform(parsedModel);
            var resolvedSceneId = ResolveSceneId(request.SceneId, parsedModel, intentId);
            var resolvedDisplayName = ResolveDisplayName(request.DisplayName, parsedModel, resolvedSceneId);
            ValidateOptions(resolvedDisplayName, request.EditionGate, request.CacheMaxAgeSeconds);
            return (parsedModel, geoTransform, resolvedSceneId, resolvedDisplayName);
        });

        BuildingSceneLayerResult tileset;
        try
        {
            tileset = job.MeasureTiling(() => BuildingSceneLayerBuilder.Build(
                model,
                transform,
                serverOptions.GeneratorTag,
                tileBytes => job.EnsureTileFits(tileBytes, new SceneOutputSize(Bytes: 0, Objects: 0)),
                cancellationToken));
        }
        catch (ArgumentException ex)
        {
            // The builder rejects a model with no renderable boundary surfaces.
            // Surface it as the documented options-invalid 400 rather than a 500.
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: CityGML document produced no renderable boundary surfaces.",
                ex);
        }

        var cacheMaxAge = request.CacheMaxAgeSeconds ?? ScenePublishHelper.DefaultCacheMaxAgeSeconds;

        var outputDirectory = await HostedScenePublishPipeline.StageAndPublishAsync(
            new HostedScenePublishRequest
            {
                ContentRootPath = _environment.ContentRootPath,
                OutputRoot = serverOptions.OutputRoot,
                IntentId = intentId,
                SceneId = sceneId,
                DisplayName = displayName,
                Description = request.Description,
                ContentKind = SceneContentKind.Buildings,
                TilesetJsonBytes = tileset.TilesetJsonBytes,
                Tiles = tileset.Tiles,
                Extent = ScenePublishHelper.ToExtent(
                    tileset.BoundsDegrees, tileset.MinHeightMeters, tileset.MaxHeightMeters),
                CacheMaxAgeSeconds = cacheMaxAge,
                EditionGate = request.EditionGate,
                RequiresAuth = request.RequiresAuth,
                CreatedBy = request.CreatedBy ?? "publisher",
                Registration = _registration,
                Storage = _storage,
                Job = job,
                Activity = activity,
                OnOverwroteStaleFinalDir = stale => CityGmlIngestLog.PromotionOverwroteStaleFinalDir(_logger, stale),
                OnStagingCleanupFailed = (dir, ex) => CityGmlIngestLog.StagingCleanupFailed(_logger, dir, ex),
                CompensateRegistrationAsync = CompensateRegistrationAsync,
            },
            cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();
        activity?.SetTag("honua.scene.id", sceneId);
        activity?.SetTag("honua.scene.building_count", tileset.BuildingCount);
        activity?.SetTag("honua.scene.surface_count", tileset.SurfaceCount);
        CityGmlIngestLog.Completed(
            _logger, intentId, sceneId, tileset.BuildingCount, tileset.SurfaceCount, stopwatch.ElapsedMilliseconds);

        return new CityGmlSceneIngestOutcome(
            sceneId,
            outputDirectory,
            tileset.BoundsDegrees,
            tileset.BuildingCount,
            tileset.SurfaceCount,
            tileset.Tiles.Count,
            tileset.Disciplines,
            tileset.Warnings);
    }

    private static CityGmlGeoTransform BuildGeoTransform(CityGmlModel model)
    {
        if (!IsGeographic(model.SourceCrs))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.LayerCrsUnknown}: CityGML source CRS " +
                $"'{model.SourceCrs}' is projected or unsupported. v1 BIM ingest supports " +
                "geographic coordinates only (EPSG:4326, EPSG:4979, or OGC CRS84).");
        }

        var latitudeFirst = model.LatitudeFirst;
        // Geographic pass-through: keep height (ellipsoidal meters) untouched and
        // swap the horizontal ordinates when the document declares latitude-first
        // axis order so the builder always receives (longitude, latitude, height).
        return latitudeFirst
            ? (x, y, z) => (y, x, z)
            : (x, y, z) => (x, y, z);
    }

    private static bool IsGeographic(string? srsName)
    {
        // A document with no declared CRS is assumed to already be in lon/lat
        // degrees (the inline-fixture / pre-projected case), matching the
        // builder's identity-transform unit tests.
        if (string.IsNullOrWhiteSpace(srsName))
        {
            return true;
        }

        if (srsName.Contains("CRS84", StringComparison.OrdinalIgnoreCase)
            || srsName.Contains("WGS84", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // SRID-classifier-guard allowlist: CityGML srsName geographic detection. Kept local
        // rather than routed through GeographicSridClassifier because it must also accept the
        // deprecated 3D code EPSG:4327, which the canonical axis-order list intentionally omits.
        var epsg = TryParseEpsgCode(srsName);
        return epsg is 4326 or 4979 or 4327;
    }

    private static int? TryParseEpsgCode(string srsName)
    {
        // Accept URN (urn:ogc:def:crs:EPSG::4979), HTTP URI (.../EPSG/0/4326), and short
        // (EPSG:4326) forms by taking the last colon- or slash-delimited integer token.
        var tokens = srsName.Split([':', '/'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = tokens.Length - 1; i >= 0; i--)
        {
            if (int.TryParse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            {
                return code;
            }
        }
        return null;
    }

    private static string ResolveSceneId(string? explicitId, CityGmlModel model, string intentId)
    {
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

        var suffix = intentId.Length >= 8 ? intentId[..8] : intentId;
        var slugBudget = SceneDatasetValidator.MaxSceneIdLength - 1 - suffix.Length;
        var seed = model.Buildings.Count > 0
            ? (model.Buildings[0].Name ?? model.Buildings[0].Id)
            : "citygml";
        var slug = ScenePublishHelper.Slugify(seed, Math.Max(1, slugBudget), "citygml");
        var candidate = $"{slug}-{suffix}".ToLowerInvariant();
        if (!SceneDatasetValidator.TryValidateSceneId(candidate, out var autoError))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: derived sceneId '{candidate}' is invalid: {autoError}. Supply an explicit sceneId.");
        }
        return candidate;
    }

    private static string ResolveDisplayName(string? explicitName, CityGmlModel model, string sceneId)
    {
        if (!string.IsNullOrEmpty(explicitName))
        {
            return explicitName;
        }

        var baseName = model.Buildings.Count > 0
            ? (model.Buildings[0].Name ?? model.Buildings[0].Id)
            : "CityGML Scene";
        // Suffix with the resolved sceneId so the default name is unique by
        // construction (the registry enforces name uniqueness), mirroring the
        // feature-layer generation default.
        var suffix = $" ({sceneId})";
        var available = SceneDatasetValidator.MaxSceneNameLength - suffix.Length;
        if (available <= 0)
        {
            return sceneId;
        }
        if (baseName.Length > available)
        {
            baseName = baseName[..available];
        }
        return baseName + suffix;
    }

    internal static void ValidateOptions(string displayName, string? editionGate, int? cacheMaxAgeSeconds)
    {
        if (!SceneDatasetValidator.TryValidateName(displayName, out var nameError))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: displayName is invalid: {nameError}");
        }

        if (!SceneDatasetValidator.TryValidateEditionGate(editionGate, out var editionError))
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.OptionsInvalid}: editionGate is invalid: {editionError}");
        }

        if (cacheMaxAgeSeconds is { } cache)
        {
            var policy = new SceneCachePolicy(cache, NoStore: false);
            if (!SceneDatasetValidator.TryValidateCachePolicy(policy, out var cacheError))
            {
                throw new ValidationException(
                    $"{SceneGenerationErrorCodes.OptionsInvalid}: cacheMaxAgeSeconds is invalid: {cacheError}");
            }
        }
    }

    internal static Task<Guid?> TryRegisterSceneAsync(
        ISceneRegistrationService? registration,
        SceneRegistrationRequest request,
        CancellationToken cancellationToken)
        => HostedScenePublishPipeline.TryRegisterSceneAsync(registration, request, cancellationToken);

    private async Task CompensateRegistrationAsync(Guid datasetId, string sceneId)
    {
        if (_registration is null)
        {
            return;
        }
        try
        {
            var deactivated = await _registration.DeactivateAsync(datasetId, CancellationToken.None).ConfigureAwait(false);
            CityGmlIngestLog.RegistrationCompensated(_logger, sceneId, datasetId, deactivated);
        }
        // Publish-pipeline compensation boundary: this is a best-effort rollback of a
        // partially-completed publish, already logged below; any exception here must
        // not mask the original failure that triggered compensation.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            CityGmlIngestLog.RegistrationCompensationFailed(_logger, sceneId, datasetId, ex);
        }
    }

    internal static partial class CityGmlIngestLog
    {
        [LoggerMessage(EventId = 8450, Level = LogLevel.Information,
            Message = "CityGML scene ingest started: intent {IntentId}, document {ByteCount} bytes")]
        public static partial void Started(ILogger logger, string intentId, int byteCount);

        [LoggerMessage(EventId = 8451, Level = LogLevel.Information,
            Message = "CityGML scene ingest completed: intent {IntentId}, scene {SceneId}, buildings {BuildingCount}, surfaces {SurfaceCount}, elapsed {ElapsedMs}ms")]
        public static partial void Completed(ILogger logger, string intentId, string sceneId, int buildingCount, int surfaceCount, long elapsedMs);

        [LoggerMessage(EventId = 8452, Level = LogLevel.Warning,
            Message = "CityGML scene ingest overwrote stale final directory {FinalDirectory} during staging promotion; the registry record now points at the new bytes.")]
        public static partial void PromotionOverwroteStaleFinalDir(ILogger logger, string finalDirectory);

        [LoggerMessage(EventId = 8453, Level = LogLevel.Warning,
            Message = "CityGML scene ingest could not delete staging directory {StagingDirectory}; subsequent ingests are unaffected but the directory may need a manual sweep.")]
        public static partial void StagingCleanupFailed(ILogger logger, string stagingDirectory, Exception exception);

        [LoggerMessage(EventId = 8454, Level = LogLevel.Warning,
            Message = "CityGML scene ingest deactivated registry record for scene {SceneId} ({DatasetId}) after staging promotion failed; deactivated={Deactivated}.")]
        public static partial void RegistrationCompensated(ILogger logger, string sceneId, Guid datasetId, bool deactivated);

        [LoggerMessage(EventId = 8455, Level = LogLevel.Error,
            Message = "CityGML scene ingest could not deactivate registry record for scene {SceneId} ({DatasetId}) after staging promotion failed; record remains Active and must be cleaned up via the admin scene CRUD path.")]
        public static partial void RegistrationCompensationFailed(ILogger logger, string sceneId, Guid datasetId, Exception exception);
    }
}

internal sealed record CityGmlSceneIngestRequest(
    byte[] Document,
    string? SceneId = null,
    string? DisplayName = null,
    string? Description = null,
    string? EditionGate = null,
    int? CacheMaxAgeSeconds = null,
    bool RequiresAuth = false,
    string? CreatedBy = null);

internal sealed record CityGmlSceneIngestOutcome(
    string SceneId,
    string AssetRoot,
    double[] BoundsDegrees,
    int BuildingCount,
    int SurfaceCount,
    int TileCount,
    IReadOnlyList<string> Disciplines,
    IReadOnlyList<string> Warnings);

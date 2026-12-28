// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Scene;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.PointCloud;
using Honua.Scene.Assets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Scene;

internal sealed partial class CopcScenePublishExecutor
{
    private const int DefaultCacheMaxAgeSeconds = 3600;

    private readonly IHostEnvironment _environment;
    private readonly IOptions<SceneGenerationServerOptions> _options;
    private readonly ILogger<CopcScenePublishExecutor> _logger;
    private readonly ISceneRegistrationService? _registration;
    private readonly ICloudFileStorage? _storage;
    private readonly SceneJobBudget _budget;

    public CopcScenePublishExecutor(
        IHostEnvironment environment,
        IOptions<SceneGenerationServerOptions> options,
        ILogger<CopcScenePublishExecutor> logger,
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

    public Task<CopcSceneIngestOutcome> IngestAsync(
        CopcSceneIngestRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Source);

        return _budget.RunAsync(
            new SceneJobSource(SceneSourceKind.Copc, request.Source.LongLength),
            (job, token) => IngestAdmittedAsync(request, job, token),
            cancellationToken);
    }

    private async Task<CopcSceneIngestOutcome> IngestAdmittedAsync(
        CopcSceneIngestRequest request,
        SceneJobLease job,
        CancellationToken cancellationToken)
    {
        var intentId = Guid.NewGuid().ToString("N");
        var (copcInfo, sceneId, displayName) = job.MeasureValidation(() =>
        {
            var info = LasPointCloudReader.ReadCopcInfo(request.Source);
            if (!info.TryValidateFileLength(request.Source.LongLength, out var lengthError))
            {
                throw new ValidationException($"{SceneGenerationErrorCodes.ModelAssetInvalid}: {lengthError}");
            }

            job.EnsurePointCount(info.PointCount);

            var resolvedSceneId = ResolveSceneId(request.SceneId, intentId);
            var resolvedDisplayName = ResolveDisplayName(request.DisplayName, resolvedSceneId);
            ValidateOptions(resolvedDisplayName, request.EditionGate, request.CacheMaxAgeSeconds);
            return (info, resolvedSceneId, resolvedDisplayName);
        });

        await PreflightConflictAsync(sceneId, cancellationToken).ConfigureAwait(false);

        var serverOptions = _options.Value;
        const string fileName = "cloud.copc.laz";
        var outputDirectory = SceneTilesetStaging.ResolveOutputDirectory(
            _environment.ContentRootPath, serverOptions.OutputRoot, sceneId);
        var stagingDirectory = SceneTilesetStaging.ResolveStagingDirectory(
            _environment.ContentRootPath, serverOptions.OutputRoot, intentId);
        string? stagingToCleanup = stagingDirectory;

        try
        {
            Directory.CreateDirectory(stagingDirectory);
            await File.WriteAllBytesAsync(Path.Join(stagingDirectory, fileName), request.Source, cancellationToken)
                .ConfigureAwait(false);
            job.ObserveScratchDirectory(stagingDirectory);

            var storagePrefix = await SceneAssetStorageUploader.UploadTreeAsync(
                new SceneAssetUpload { Storage = _storage, StagingDirectory = stagingDirectory, OutputDirectory = outputDirectory, SceneId = sceneId }, job, cancellationToken).ConfigureAwait(false);
            if (storagePrefix is not null)
            {
                await SceneAssetHydration.WriteMarkerAsync(
                    stagingDirectory,
                    SceneAssetHydration.BuildToken(job.DatasetId, storagePrefix),
                    cancellationToken).ConfigureAwait(false);
                job.ObserveScratchDirectory(stagingDirectory);
            }

            var record = new SceneDatasetRecord
            {
                DatasetId = job.DatasetId,
                Id = sceneId,
                Name = displayName,
                Description = request.Description,
                AssetRoot = outputDirectory,
                AssetStoragePrefix = storagePrefix,
                TilesetFileName = fileName,
                DatasetType = SceneDatasetType.PointCloud,
                ServingFormat = SceneServingFormat.Copc,
                ContentKind = SceneContentKind.PointCloud,
                CachePolicy = new SceneCachePolicy(request.CacheMaxAgeSeconds ?? DefaultCacheMaxAgeSeconds, NoStore: false),
                EditionGate = request.EditionGate,
                RequiresAuth = request.RequiresAuth,
                IsPublic = !request.RequiresAuth,
                Status = SceneDatasetStatus.Active,
                Revision = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = request.CreatedBy ?? "publisher"
            };
            var registeredId = await TryRegisterAsync(record, cancellationToken).ConfigureAwait(false);

            try
            {
                SceneTilesetStaging.PromoteStagingToFinal(
                    stagingDirectory,
                    outputDirectory,
                    stale => Log.OverwroteStaleDir(_logger, stale));
            }
            catch
            {
                if (registeredId is { } id && _registration is not null)
                {
                    await _registration.DeactivateAsync(id, CancellationToken.None).ConfigureAwait(false);
                }
                throw;
            }

            stagingToCleanup = null;
            Log.Completed(_logger, sceneId, copcInfo.PointCount, request.Source.Length);
            return new CopcSceneIngestOutcome(
                sceneId,
                outputDirectory,
                fileName,
                copcInfo);
        }
        finally
        {
            if (stagingToCleanup is not null)
            {
                SceneTilesetStaging.TryDeleteStaging(
                    stagingToCleanup,
                    ex => Log.StagingCleanupFailed(_logger, stagingToCleanup, ex));
            }
        }
    }

    private static string ResolveSceneId(string? explicitId, string intentId)
    {
        if (!string.IsNullOrEmpty(explicitId))
        {
            var normalized = explicitId.ToLowerInvariant();
            if (!SceneDatasetValidator.TryValidateSceneId(normalized, out var error))
            {
                throw new ValidationException($"{SceneGenerationErrorCodes.OptionsInvalid}: sceneId is invalid: {error}");
            }
            return normalized;
        }

        var suffix = intentId.Length >= 8 ? intentId[..8] : intentId;
        return $"copc-{suffix}".ToLowerInvariant();
    }

    private static string ResolveDisplayName(string? explicitName, string sceneId)
        => string.IsNullOrEmpty(explicitName) ? $"COPC Point Cloud ({sceneId})" : explicitName;

    private static void ValidateOptions(string displayName, string? editionGate, int? cacheMaxAgeSeconds)
    {
        if (!SceneDatasetValidator.TryValidateName(displayName, out var nameError))
        {
            throw new ValidationException($"{SceneGenerationErrorCodes.OptionsInvalid}: displayName is invalid: {nameError}");
        }

        if (!SceneDatasetValidator.TryValidateEditionGate(editionGate, out var editionError))
        {
            throw new ValidationException($"{SceneGenerationErrorCodes.OptionsInvalid}: editionGate is invalid: {editionError}");
        }

        if (cacheMaxAgeSeconds is { } cache
            && !SceneDatasetValidator.TryValidateCachePolicy(new SceneCachePolicy(cache, NoStore: false), out var cacheError))
        {
            throw new ValidationException($"{SceneGenerationErrorCodes.OptionsInvalid}: cacheMaxAgeSeconds is invalid: {cacheError}");
        }
    }

    private async Task PreflightConflictAsync(string sceneId, CancellationToken cancellationToken)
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

    private async Task<Guid?> TryRegisterAsync(
        SceneDatasetRecord record,
        CancellationToken cancellationToken)
    {
        if (_registration is null)
        {
            return null;
        }

        try
        {
            var saved = await _registration.RegisterAsync(record, cancellationToken).ConfigureAwait(false);
            return saved?.DatasetId is { } id && id != Guid.Empty ? id : record.DatasetId;
        }
        catch (SceneDatasetAlreadyExistsException ex)
        {
            throw new ValidationException(
                $"{SceneGenerationErrorCodes.SceneRegistrationConflict}: A scene dataset with id '{record.Id}' or name '{record.Name}' already exists.",
                ex);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 8476, Level = LogLevel.Information,
            Message = "Registered direct COPC scene {SceneId} ({PointCount} points, {ByteCount} bytes).")]
        public static partial void Completed(ILogger logger, string sceneId, ulong pointCount, int byteCount);

        [LoggerMessage(EventId = 8477, Level = LogLevel.Warning,
            Message = "COPC ingest overwrote stale final directory {FinalDirectory}.")]
        public static partial void OverwroteStaleDir(ILogger logger, string finalDirectory);

        [LoggerMessage(EventId = 8478, Level = LogLevel.Warning,
            Message = "COPC ingest could not delete staging directory {StagingDirectory}.")]
        public static partial void StagingCleanupFailed(ILogger logger, string stagingDirectory, Exception exception);
    }
}

internal sealed record CopcSceneIngestRequest(
    byte[] Source,
    string? SceneId = null,
    string? DisplayName = null,
    string? Description = null,
    string? EditionGate = null,
    int? CacheMaxAgeSeconds = null,
    bool RequiresAuth = false,
    string? CreatedBy = null);

internal sealed record CopcSceneIngestOutcome(
    string SceneId,
    string AssetRoot,
    string FileName,
    CopcInfo CopcInfo);

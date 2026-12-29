// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.ControlPlane;
using Honua.Infrastructure.Caching;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing;

// A package that declares registration is not returned until every intent is durable, so a result never points at an unregistered output.
internal sealed partial class GeoprocessingRasterOutputRegistrar(
    IServiceScopeFactory serviceScopeFactory,
    ILogger<GeoprocessingRasterOutputRegistrar> logger,
    Honua.Core.Features.Geoprocessing.Abstractions.IGeoprocessingOutputObjectStore? outputStore = null)
{
    private const string CogCatalogTargetPrefix = "cog-catalog:";
    private const string PostgisTargetPrefix = "postgis:";

    public static bool HasRegistrationIntents(ExecutionJobRecord job)
        => job.Spec.Parameters.Keys.Any(static key => key.StartsWith(
            ExecutionJobParameterKeys.GeoprocessingOutputRegistrationPrefix, StringComparison.Ordinal));

    public async Task<AnalysisResultPackage> EnsureRegisteredAsync(
        ExecutionJobRecord job,
        AnalysisResultPackage package,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(package);

        if (job.Status != ExecutionJobStatus.Succeeded)
        {
            return package;
        }

        var intents = CollectIntents(job);
        if (intents.Count == 0)
        {
            return package;
        }

        var descriptors = CollectDescriptors(job);
        var registeredByOutput = new Dictionary<string, RegisteredOutputInfo>(StringComparer.Ordinal);

        using var scope = serviceScopeFactory.CreateScope();

        foreach (var (outputName, target) in intents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!descriptors.TryGetValue(outputName, out var descriptor))
            {
                throw new GeoprocessingValidationException(
                    $"Output registration for '{outputName}' cannot complete: the job published no typed "
                    + "output descriptor with that name.");
            }

            registeredByOutput[outputName] = await RegisterSingleOutputAsync(
                new OutputRegistrationContext
                {
                    Job = job,
                    OutputName = outputName,
                    Target = target,
                    Descriptor = descriptor,
                    Services = scope.ServiceProvider,
                },
                cancellationToken).ConfigureAwait(false);
        }

        return ApplyRegistrationMetadata(package, registeredByOutput);
    }

    private async Task<RegisteredOutputInfo> RegisterSingleOutputAsync(
        OutputRegistrationContext context,
        CancellationToken cancellationToken)
    {
        if (context.Descriptor is not StagedObjectRasterOutputDescriptor staged)
        {
            throw new GeoprocessingValidationException(
                $"Output registration for '{context.OutputName}' requires a staged object artifact; "
                + $"'{context.Descriptor.GetType().Name}' outputs cannot register into a raster catalog.");
        }

        if (RasterOutputDescriptorValidator.LooksLikeZarr(staged.Content.MediaType, staged.ObjectKey))
        {
            // Defense in depth: publication already rejects Zarr fail-closed;
            // a Zarr row must never reach cloud_raster_catalog or raster_data.
            throw new GeoprocessingValidationException(
                $"Output registration for '{context.OutputName}' names a Zarr hierarchy, which cannot be "
                + "registered into the raster catalog (#3103).");
        }

        if (context.Target.StartsWith(PostgisTargetPrefix, StringComparison.Ordinal))
        {
            return await RegisterPostgisOutputAsync(context, staged, cancellationToken).ConfigureAwait(false);
        }

        return await RegisterCogOutputAsync(context, staged, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RegisteredOutputInfo> RegisterPostgisOutputAsync(
        OutputRegistrationContext context,
        StagedObjectRasterOutputDescriptor staged,
        CancellationToken cancellationToken)
    {
        var layerId = ParsePositiveLayerId(context.OutputName, context.Target, PostgisTargetPrefix);
        var postgisLoader = context.Services.GetService<IStagedRasterPostgisLoader>()
            ?? throw new InvalidOperationException(
                "Output registration requires the PostGIS staged raster loader, which is not configured in this deployment.");

        await EnsureStagedPostgisObjectLeasedAsync(context, staged, cancellationToken).ConfigureAwait(false);
        var loaded = await postgisLoader
            .LoadFromStagedObjectAsync(BuildPostgisLoadRequest(context, layerId, staged), cancellationToken)
            .ConfigureAwait(false);
        if (context.Services.GetService<OutputCacheInvalidationService>() is { } cacheInvalidator)
        {
            await cacheInvalidator.InvalidateStorageLayerAsync(layerId, CancellationToken.None).ConfigureAwait(false);
        }

        Log.PostgisOutputRegistered(logger, context.Job.OperationId, context.OutputName, layerId, loaded.RasterId);
        return BuildPostgisRegisteredInfo(layerId, loaded);
    }

    private async Task EnsureStagedPostgisObjectLeasedAsync(
        OutputRegistrationContext context,
        StagedObjectRasterOutputDescriptor staged,
        CancellationToken cancellationToken)
    {
        if (!RasterOutputContentRoutes.CanServe(outputStore, staged.Provider.ToString(), staged.StoreReference))
        {
            throw new InvalidOperationException(
                $"Output registration for '{context.OutputName}' of job '{context.Job.OperationId}' cannot read staged object "
                + $"'{staged.ObjectKey}': no matching output store is configured on this host.");
        }

        var leased = await outputStore!.TryAcquireReadLeaseAsync(
            staged.ObjectKey, TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
        if (!leased)
        {
            throw new InvalidOperationException(
                $"Registered output '{context.OutputName}' of job '{context.Job.OperationId}' references staged object "
                + $"'{staged.ObjectKey}' which is unavailable in the output store.");
        }
    }

    private static RegisteredOutputInfo BuildPostgisRegisteredInfo(int layerId, StagedRasterPostgisLoadResult loaded) => new()
    {
        LayerId = layerId,
        RasterId = loaded.RasterId,
        Target = StagedRasterImportConstants.PostgisTarget,
        StatisticsBands = loaded.StatisticsBands,
        OverviewFactors = loaded.OverviewFactorsBuilt,
        Srid = loaded.Srid,
    };

    private async Task<RegisteredOutputInfo> RegisterCogOutputAsync(
        OutputRegistrationContext context,
        StagedObjectRasterOutputDescriptor staged,
        CancellationToken cancellationToken)
    {
        var layerId = ParsePositiveLayerId(context.OutputName, context.Target, CogCatalogTargetPrefix);
        if (staged.Provider == CloudStorageProvider.Local)
        {
            // The COG serving surface intentionally has no Local range reader.
            throw new GeoprocessingValidationException(
                $"Output registration for '{context.OutputName}' references local staged storage, which cannot "
                + "be served by the cloud COG catalog. Use an AwsS3 or AzureBlob staged output provider.");
        }

        var cogStore = context.Services.GetService<ICogStore>()
            ?? throw new InvalidOperationException(
                "Output registration requires the COG catalog store, which is not configured in this deployment.");

        var rasterId = await RegisterCogWithHoldAsync(cogStore, (context, staged, layerId), cancellationToken)
            .ConfigureAwait(false);
        Log.OutputRegistered(logger, context.Job.OperationId, context.OutputName, layerId, rasterId);
        return new RegisteredOutputInfo
        {
            LayerId = layerId,
            RasterId = rasterId,
            Target = StagedRasterImportConstants.CogCatalogTarget,
        };
    }

    private async Task<long> RegisterCogWithHoldAsync(
        ICogStore cogStore,
        (OutputRegistrationContext Context, StagedObjectRasterOutputDescriptor Staged, int LayerId) target,
        CancellationToken cancellationToken)
    {
        var holdResult = await EnsureRetentionHoldAsync(
            target.Context.Job.OperationId, target.Context.OutputName, target.Staged, cancellationToken).ConfigureAwait(false);
        try
        {
            var rasterId = await RegisterOrGetAsync(cogStore, target.LayerId, target.Staged, cancellationToken)
                .ConfigureAwait(false);
            _ = await EnsureRetentionHoldAsync(
                target.Context.Job.OperationId, target.Context.OutputName, target.Staged, cancellationToken).ConfigureAwait(false);
            return rasterId;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (holdResult == Honua.Core.Features.Geoprocessing.Abstractions.GeoprocessingRetentionHoldResult.Added)
            {
                await ReleaseNewHoldIfRegistrationAbsentAsync(cogStore, target.LayerId, target.Staged).ConfigureAwait(false);
            }

            throw;
        }
    }

    private static int ParsePositiveLayerId(string outputName, string target, string prefix)
    {
        if (!target.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(target.AsSpan(prefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId)
            || layerId <= 0)
        {
            throw new GeoprocessingValidationException(
                $"Output registration for '{outputName}' has an invalid target '{target}'. Expected '{prefix}{{layerId}}'.");
        }

        return layerId;
    }

    private StagedRasterPostgisLoadRequest BuildPostgisLoadRequest(
        OutputRegistrationContext context,
        int layerId,
        StagedObjectRasterOutputDescriptor staged)
    {
        var p = context.Job.Spec.Parameters;
        var name = p.TryGetValue(StagedRasterImportConstants.ParamName, out var rawName) && !string.IsNullOrWhiteSpace(rawName)
            ? rawName
            : $"gp-output:{staged.JobId}:{staged.OutputName}";
        var desc = p.TryGetValue(StagedRasterImportConstants.ParamDescription, out var rawDesc) && !string.IsNullOrWhiteSpace(rawDesc)
            ? rawDesc
            : $"Staged raster output '{staged.OutputName}' of job '{staged.JobId}' (attempt {staged.AttemptNumber}).";
        var acq = p.TryGetValue(StagedRasterImportConstants.ParamAcquisitionDate, out var rawAcq)
            && DateTimeOffset.TryParse(rawAcq, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedAcq)
            ? parsedAcq : (DateTimeOffset?)null;
        var srid = p.TryGetValue(StagedRasterImportConstants.ParamSrid, out var rawSrid)
            && int.TryParse(rawSrid, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSrid)
            ? parsedSrid : (int?)null;
        var noData = p.TryGetValue(StagedRasterImportConstants.ParamNoData, out var rawNoData)
            && double.TryParse(rawNoData, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedNoData)
            ? parsedNoData : (double?)null;

        return new StagedRasterPostgisLoadRequest
        {
            LayerId = layerId,
            Name = name,
            Description = desc,
            AcquisitionDate = acq,
            SourceJobKey = $"gp-output:{staged.JobId}:{staged.OutputName}",
            Descriptor = staged,
            OutputStore = outputStore!,
            ExplicitSrid = srid,
            ExplicitNoData = noData,
            OverviewFactors = ParseIntCsv(p.GetValueOrDefault(StagedRasterImportConstants.ParamOverviewFactors)),
            TileZoomLevels = ParseIntCsv(p.GetValueOrDefault(StagedRasterImportConstants.ParamTileZoomLevels)),
            SecondBandIsAlpha = string.Equals(p.GetValueOrDefault(StagedRasterImportConstants.ParamSecondBandIsAlpha), "true", StringComparison.OrdinalIgnoreCase),
            FourthBandIsAlpha = string.Equals(p.GetValueOrDefault(StagedRasterImportConstants.ParamFourthBandIsAlpha), "true", StringComparison.OrdinalIgnoreCase),
        };
    }

    private static int[] ParseIntCsv(string? csv)
        => string.IsNullOrWhiteSpace(csv)
            ? []
            : csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1)
                .Where(static v => v >= 0)
                .ToArray();

    private async Task ReleaseNewHoldIfRegistrationAbsentAsync(
        ICogStore cogStore,
        int layerId,
        StagedObjectRasterOutputDescriptor staged)
    {
        try
        {
            // Compensation is not interrupted by request cancellation. If the catalog cannot be
            // queried, retain the hold fail-safe; release it only after proving no matching row won.
            var existing = await FindExistingAsync(
                cogStore, layerId, staged, CancellationToken.None).ConfigureAwait(false);
            if (existing is null)
            {
                await outputStore!.ReleaseRetentionHoldAsync(
                    staged.ObjectKey, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception cleanupException) when (cleanupException is not OutOfMemoryException)
        {
            Log.RetentionHoldCompensationFailed(logger, staged.ObjectKey, cleanupException);
        }
    }

    private async Task<Honua.Core.Features.Geoprocessing.Abstractions.GeoprocessingRetentionHoldResult> EnsureRetentionHoldAsync(
        string jobId,
        string outputName,
        StagedObjectRasterOutputDescriptor staged,
        CancellationToken cancellationToken)
    {
        if (!RasterOutputContentRoutes.CanServe(outputStore, staged.Provider.ToString(), staged.StoreReference))
        {
            throw new InvalidOperationException(
                $"Output registration for '{outputName}' of job '{jobId}' cannot protect staged object "
                + $"'{staged.ObjectKey}': no matching output store is configured on this host.");
        }

        var result = await outputStore!.SetRetentionHoldAsync(
            staged.ObjectKey, cancellationToken).ConfigureAwait(false);
        if (result == Honua.Core.Features.Geoprocessing.Abstractions.GeoprocessingRetentionHoldResult.ObjectMissing)
        {
            throw new InvalidOperationException(
                $"Registered output '{outputName}' of job '{jobId}' references staged object "
                + $"'{staged.ObjectKey}' which no longer exists in the output store.");
        }

        return result;
    }

    private static async Task<long> RegisterOrGetAsync(
        ICogStore cogStore,
        int layerId,
        StagedObjectRasterOutputDescriptor staged,
        CancellationToken cancellationToken)
    {
        var existing = await FindExistingAsync(cogStore, layerId, staged, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing.Value;
        }

        try
        {
            var registered = await cogStore.RegisterAsync(
                new CogRegistrationRequest
                {
                    LayerId = layerId,
                    Name = $"gp-output:{staged.JobId}:{staged.OutputName}",
                    Description = $"Geoprocessing output '{staged.OutputName}' of job '{staged.JobId}' "
                        + $"(attempt {staged.AttemptNumber}).",
                    Provider = staged.Provider,
                    Bucket = staged.StoreReference,
                    ObjectKey = staged.ObjectKey,
                },
                cancellationToken).ConfigureAwait(false);
            return registered.Id;
        }
        catch (InvalidOperationException)
        {
            // uq_cloud_raster_object won the race for a concurrent replay: the row for
            // this exact immutable object identity already exists — converge on it.
            var raced = await FindExistingAsync(cogStore, layerId, staged, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                return raced.Value;
            }

            throw;
        }
    }

    private static async Task<long?> FindExistingAsync(
        ICogStore cogStore,
        int layerId,
        StagedObjectRasterOutputDescriptor staged,
        CancellationToken cancellationToken)
    {
        var registrations = await cogStore.ListByLayerAsync(layerId, cancellationToken).ConfigureAwait(false);
        return registrations
            .FirstOrDefault(candidate =>
                candidate.Provider == staged.Provider
                && string.Equals(candidate.Bucket, staged.StoreReference, StringComparison.Ordinal)
                && string.Equals(candidate.ObjectKey, staged.ObjectKey, StringComparison.Ordinal))
            ?.Id;
    }

    private static Dictionary<string, string> CollectIntents(ExecutionJobRecord job)
    {
        var intents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in job.Spec.Parameters.Where(static parameter =>
                     parameter.Key.StartsWith(
                         ExecutionJobParameterKeys.GeoprocessingOutputRegistrationPrefix,
                         StringComparison.Ordinal)))
        {
            var outputName = key[ExecutionJobParameterKeys.GeoprocessingOutputRegistrationPrefix.Length..];
            if (!string.IsNullOrWhiteSpace(outputName) && !string.IsNullOrWhiteSpace(value))
            {
                intents[outputName] = value.Trim();
            }
        }

        return intents;
    }

    private static Dictionary<string, RasterOutputDescriptor> CollectDescriptors(ExecutionJobRecord job)
    {
        var descriptors = new Dictionary<string, RasterOutputDescriptor>(StringComparer.Ordinal);
        var parsedDescriptors = job.ArtifactReferences
            .Select(static reference => RasterOutputJson.TryDeserialize(reference, out var descriptor)
                ? descriptor
                : null)
            .Where(static descriptor => descriptor is not null);
        foreach (var descriptor in parsedDescriptors)
        {
            descriptors[descriptor!.OutputName] = descriptor;
        }

        return descriptors;
    }

    private static AnalysisResultPackage ApplyRegistrationMetadata(
        AnalysisResultPackage package,
        Dictionary<string, RegisteredOutputInfo> registeredByOutput)
    {
        if (registeredByOutput.Count == 0)
        {
            return package;
        }

        var artifacts = package.Artifacts
            .Select(artifact => ApplyArtifactRegistrationMetadata(artifact, registeredByOutput))
            .ToArray();
        return package with { Artifacts = artifacts };
    }

    private static ArtifactRef ApplyArtifactRegistrationMetadata(
        ArtifactRef artifact,
        Dictionary<string, RegisteredOutputInfo> registeredByOutput)
    {
        if (!artifact.Metadata.TryGetValue(RasterOutputArtifactMetadata.OutputName, out var outputName)
            || !registeredByOutput.TryGetValue(outputName, out var registration))
        {
            return artifact;
        }

        var metadata = new Dictionary<string, string>(artifact.Metadata, StringComparer.Ordinal)
        {
            [RasterOutputArtifactMetadata.RegisteredLayerId] = registration.LayerId.ToString(CultureInfo.InvariantCulture),
            [RasterOutputArtifactMetadata.RegisteredCatalogRasterId] = registration.RasterId.ToString(CultureInfo.InvariantCulture),
            [RasterOutputArtifactMetadata.RegisteredTarget] = registration.Target,
        };
        if (registration.StatisticsBands.HasValue)
        {
            metadata[RasterOutputArtifactMetadata.RegisteredStatisticsBands] =
                registration.StatisticsBands.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (registration.OverviewFactors is { Length: > 0 } factors)
        {
            metadata[RasterOutputArtifactMetadata.RegisteredOverviewFactors] =
                string.Join(",", factors.Select(static f => f.ToString(CultureInfo.InvariantCulture)));
        }

        if (registration.Srid.HasValue)
        {
            metadata[RasterOutputArtifactMetadata.RegisteredSrid] = registration.Srid.Value.ToString(CultureInfo.InvariantCulture);
        }

        return artifact with { Metadata = metadata };
    }

    private sealed class OutputRegistrationContext
    {
        public required ExecutionJobRecord Job { get; init; }
        public required string OutputName { get; init; }
        public required string Target { get; init; }
        public required RasterOutputDescriptor Descriptor { get; init; }
        public required IServiceProvider Services { get; init; }
    }

    private sealed class RegisteredOutputInfo
    {
        public required int LayerId { get; init; }
        public required long RasterId { get; init; }
        public required string Target { get; init; }
        public int? StatisticsBands { get; init; }
        public int[]? OverviewFactors { get; init; }
        public int? Srid { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(8031, LogLevel.Information,
            "Registered geoprocessing output '{OutputName}' of job {OperationId} into the COG catalog (layer {LayerId}, raster {RasterId})")]
        public static partial void OutputRegistered(
            ILogger logger, string operationId, string outputName, int layerId, long rasterId);

        [LoggerMessage(8032, LogLevel.Warning,
            "Could not compensate retention hold for staged object {ObjectKey} after catalog registration failed")]
        public static partial void RetentionHoldCompensationFailed(
            ILogger logger, string objectKey, Exception exception);

        [LoggerMessage(8047, LogLevel.Information,
            "Loaded staged geoprocessing output '{OutputName}' of job {OperationId} into PostGIS raster store (layer {LayerId}, raster {RasterId})")]
        public static partial void PostgisOutputRegistered(
            ILogger logger, string operationId, string outputName, int layerId, long rasterId);
    }
}

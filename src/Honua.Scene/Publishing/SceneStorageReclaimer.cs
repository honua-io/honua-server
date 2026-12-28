// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene.Assets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Scene;

// Deletes stored scene output that no scene can serve any more: the objects of jobs that failed after
// their upload, of scenes that were deleted or replaced, and of jobs whose process stopped before it
// closed them, plus orphaned server-owned directories under OutputRoot past the grace period.
internal sealed partial class SceneStorageReclaimer(
    ISceneJobLedger ledger,
    TimeProvider clock,
    ILogger<SceneStorageReclaimer> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private const int OutputsPerSweep = 100;

    private const int ObjectsPerPage = 1000;

    private const string StagingPrefix = ".staging-";

    public ICloudFileStorage? Storage { get; init; }

    public IOptions<SceneGenerationServerOptions>? GenerationOptions { get; init; }

    public IHostEnvironment? HostEnvironment { get; init; }

    public IServiceScopeFactory? ScopeFactory { get; init; }

    // Readers that resolved a scene just before it stopped being served finish within this time.
    public TimeSpan Grace { get; init; } = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Storage is null && (GenerationOptions is null || HostEnvironment is null))
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await SweepAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown interrupts a pending timer or sweep.
        }
    }

    internal async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var reclaimed = 0;
        if (Storage is not null)
        {
            reclaimed += await SweepObjectStoreAsync(Storage, cancellationToken).ConfigureAwait(false);
        }

        reclaimed += await ReclaimOrphanedLocalDirectoriesAsync(cancellationToken).ConfigureAwait(false);
        return reclaimed;
    }

    private async Task<int> SweepObjectStoreAsync(ICloudFileStorage objects, CancellationToken cancellationToken)
    {
        IReadOnlyList<SceneStoredOutput> outputs;
        try
        {
            outputs = await ledger.ListReclaimableOutputAsync(Grace, OutputsPerSweep, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogSweepFailed(logger, ex);
            return 0;
        }

        var reclaimed = 0;
        foreach (var output in outputs)
        {
            if (await TryReclaimAsync(objects, output, cancellationToken).ConfigureAwait(false))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    internal async Task<int> ReclaimOrphanedLocalDirectoriesAsync(CancellationToken cancellationToken)
    {
        if (GenerationOptions?.Value.OutputRoot is not { Length: > 0 } outputRoot
            || HostEnvironment is null)
        {
            return 0;
        }

        var rooted = Path.IsPathRooted(outputRoot)
            ? outputRoot
            : Path.Join(HostEnvironment.ContentRootPath, outputRoot);
        var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rooted));
        if (!Directory.Exists(canonicalRoot))
        {
            return 0;
        }

        var referencedRoots = await LoadReferencedAssetRootsAsync(cancellationToken).ConfigureAwait(false);
        if (referencedRoots is null)
        {
            return 0;
        }

        var sweep = new LocalReclaimSweep(canonicalRoot + Path.DirectorySeparatorChar, referencedRoots, clock.GetUtcNow() - Grace);
        var deleted = 0;

        foreach (var candidate in Directory.EnumerateDirectories(canonicalRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryReclaimLocalDirectory(candidate, sweep))
            {
                deleted++;
            }
        }

        return deleted;
    }

    private readonly record struct LocalReclaimSweep(
        string RootPrefix,
        HashSet<string> ReferencedRoots,
        DateTimeOffset Cutoff);

    private async Task<HashSet<string>?> LoadReferencedAssetRootsAsync(CancellationToken cancellationToken)
    {
        if (ScopeFactory is null || HostEnvironment is null)
        {
            return null;
        }

        try
        {
            await using var scope = ScopeFactory.CreateAsyncScope();
            var registration = scope.ServiceProvider.GetService<ISceneRegistrationService>();
            if (registration is null)
            {
                return null;
            }

            var records = await registration.ListAsync(includeInactive: false, cancellationToken).ConfigureAwait(false);
            var active = new HashSet<string>(StringComparer.Ordinal);
            foreach (var record in records)
            {
                if (string.IsNullOrWhiteSpace(record.AssetRoot))
                {
                    continue;
                }

                var rooted = Path.IsPathRooted(record.AssetRoot)
                    ? record.AssetRoot
                    : Path.Join(HostEnvironment.ContentRootPath, record.AssetRoot);
                active.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(rooted)));
            }

            return active;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogSweepFailed(logger, ex);
            return null;
        }
    }

    private bool TryReclaimLocalDirectory(string candidate, LocalReclaimSweep sweep)
    {
        try
        {
            var info = new DirectoryInfo(candidate);
            if (!IsServerOwnedDirectory(info) || !CanDeleteOwnedLocalDirectory(info, sweep))
            {
                return false;
            }

            Directory.Delete(Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)), recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogLocalReclaimFailed(logger, ex);
            return false;
        }
    }

    private static bool IsServerOwnedDirectory(DirectoryInfo info)
        => info.Name.StartsWith(StagingPrefix, StringComparison.Ordinal)
            || File.Exists(Path.Join(info.FullName, SceneAssetHydration.MarkerFileName));

    private static bool CanDeleteOwnedLocalDirectory(DirectoryInfo info, LocalReclaimSweep sweep)
    {
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        if (new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) > sweep.Cutoff)
        {
            return false;
        }

        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(info.FullName));
        return canonical.StartsWith(sweep.RootPrefix, StringComparison.Ordinal)
            && !IsReferencedOrContainsReferencedRoot(canonical, sweep.ReferencedRoots);
    }

    internal static bool IsReferencedOrContainsReferencedRoot(
        string canonicalCandidate,
        IReadOnlySet<string> referencedRoots)
    {
        if (referencedRoots.Contains(canonicalCandidate))
        {
            return true;
        }

        var nestedPrefix = canonicalCandidate + Path.DirectorySeparatorChar;
        foreach (var root in referencedRoots)
        {
            if (root.StartsWith(nestedPrefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> TryReclaimAsync(
        ICloudFileStorage objects,
        SceneStoredOutput output,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await ledger.TryClaimUnservedOutputAsync(output.JobId, Grace, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            if (!await DeletePrefixAsync(objects, output.StoragePrefix, cancellationToken).ConfigureAwait(false))
            {
                LogObjectsRemain(logger, output.JobId);
                return false;
            }

            await ledger.MarkReclaimedAsync(output.JobId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            LogReclaimFailed(logger, output.JobId, ex);
            return false;
        }
    }

    // The recorded prefix carries the provider's key prefix, which listing adds again. Returns true once
    // nothing is left under the prefix.
    private static async Task<bool> DeletePrefixAsync(
        ICloudFileStorage objects,
        string prefix,
        CancellationToken cancellationToken)
    {
        var keyPrefix = objects.ObjectKeyPrefix ?? string.Empty;
        var folder = prefix.StartsWith(keyPrefix, StringComparison.Ordinal) ? prefix[keyPrefix.Length..] : prefix;
        while (true)
        {
            var page = await objects.ListFilesAsync(folder, ObjectsPerPage, includeMetadata: false, cancellationToken)
                .ConfigureAwait(false);
            if (page.Count == 0)
            {
                return true;
            }

            var deleted = 0;
            foreach (var file in page)
            {
                var ok = await objects.DeleteAsync(file.FileId, cancellationToken).ConfigureAwait(false);
                var outcome = ok ? SceneOriginOutcome.Ok : SceneOriginOutcome.Error;
                SceneDeliveryMetrics.RecordOriginRequest(
                    new SceneOriginEvent(SceneOriginKind.ObjectStore, SceneOriginOperation.Delete, outcome));
                deleted += ok ? 1 : 0;
            }

            if (deleted == 0)
            {
                return false;
            }
        }
    }

    [LoggerMessage(EventId = 8535, Level = LogLevel.Warning,
        Message = "Unserved scene output could not be listed; the next sweep tries again.")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 8536, Level = LogLevel.Warning,
        Message = "Stored output of scene job {JobId} could not be deleted; the next sweep tries again.")]
    private static partial void LogReclaimFailed(ILogger logger, Guid jobId, Exception exception);

    [LoggerMessage(EventId = 8537, Level = LogLevel.Warning,
        Message = "Some stored output of scene job {JobId} was not deleted; the next sweep tries again.")]
    private static partial void LogObjectsRemain(ILogger logger, Guid jobId);

    [LoggerMessage(EventId = 8539, Level = LogLevel.Warning,
        Message = "Orphaned local scene directory could not be deleted; the next sweep tries again.")]
    private static partial void LogLocalReclaimFailed(ILogger logger, Exception exception);
}

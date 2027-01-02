// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Progress;
using Honua.Server.Features.Admin.TileOperations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.Exports;

internal readonly record struct ExportListPage(int? Limit = null, int? Offset = null);

internal sealed record ExportCatalogDependencies
{
    public required ICloudFileStorage Storage { get; init; }

    public required IOptions<CloudStorageOptions> Options { get; init; }

    public required ITileCacheJobService Jobs { get; init; }

    public PublicExportRevocationService? PublicRevocation { get; init; }

    // Durable promoted-export records; a revocation removes the record, so it decides whether the
    // public copy a job once promoted is still served.
    public IPublicExportStateStore? PublicState { get; init; }

    public ILogger<ExportCatalog>? Logger { get; init; }
}

// Describes Exports from what storage and the job log hold: the pointer names the current Version,
// version folders hold earlier ones, and the newest export job says whether one is running or failed.
internal sealed partial class ExportCatalog(ExportCatalogDependencies deps)
{
    private readonly ICloudFileStorage storage = deps.Storage;
    private readonly IOptions<CloudStorageOptions> options = deps.Options;
    private readonly ITileCacheJobService jobs = deps.Jobs;
    private readonly PublicExportRevocationService? publicRevocation = deps.PublicRevocation;
    private readonly IPublicExportStateStore? publicState = deps.PublicState;
    private readonly ILogger<ExportCatalog> logger = deps.Logger ?? NullLogger<ExportCatalog>.Instance;
    internal const string NotPublicReason = "The public data path is not enabled for Exports on this installation.";
    internal const string PublicCopyWithdrawnReason =
        "The public copy of this Export was withdrawn because its Layer is no longer public or the Export was unpublished.";
    internal const string CancelledMessage = "The export job was cancelled before it produced a Version.";
    internal const int DefaultListLimit = 50;
    internal const int MaxListLimit = 200;
    internal const int MaxVersionsReturned = 100;

    internal sealed record CatalogSnapshot(
        IReadOnlyList<CloudFile> Files,
        IReadOnlyList<TileOperationProgress> ExportJobs);

    internal sealed record ExportState
    {
        public required string ExportId { get; init; }

        public required ExportStore Store { get; init; }

        public ExportVersion? Current { get; init; }

        public required List<string> VersionIds { get; init; }

        public TileOperationProgress? Job { get; init; }

        public TileOperationProgress? SourceJob { get; init; }

        public PublicExportDeliveryStatus? PublicDelivery { get; init; }
    }

    public async Task<bool> HasActiveJobAsync(string exportId, CancellationToken cancellationToken)
    {
        var exportJobs = await ExportJobsAsync(cancellationToken).ConfigureAwait(false);
        return exportJobs.Any(job => job.ExportId == exportId && job.Status is OperationStatus.Queued or OperationStatus.Processing);
    }

    public async Task<IReadOnlyList<ExportResponse>> ListAsync(
        string baseUrl, ExportListPage page, CancellationToken cancellationToken)
    {
        var pageLimit = Math.Clamp(page.Limit ?? DefaultListLimit, 1, MaxListLimit);
        var pageOffset = Math.Max(0, page.Offset ?? 0);
        var snapshot = await CaptureSnapshotAsync(subFolder: null, cancellationToken).ConfigureAwait(false);
        var (ids, exportsWithVersionsOrJobs) = IndexExports(snapshot);
        var items = new List<ExportResponse>();
        foreach (var id in ids)
        {
            if (pageOffset > 0)
            {
                pageOffset -= await CountsTowardOffsetAsync(id, exportsWithVersionsOrJobs, cancellationToken)
                    .ConfigureAwait(false) ? 1 : 0;
                continue;
            }

            var state = await LoadStateAsync(id, snapshot, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                continue;
            }

            items.Add(DescribeSummary(state, baseUrl));
            if (items.Count == pageLimit)
            {
                break;
            }
        }

        return items;
    }

    private async ValueTask<bool> CountsTowardOffsetAsync(
        string id, HashSet<string> exportsWithVersionsOrJobs, CancellationToken cancellationToken)
    {
        // Versions and jobs are enough to count a row. Only pointer-only entries need a storage read.
        return exportsWithVersionsOrJobs.Contains(id) ||
            await ReadCurrentAsync(ExportStore.Create(storage, options.Value, id), id, cancellationToken)
                .ConfigureAwait(false) is not null;
    }

    internal static (IEnumerable<string> Ids, HashSet<string> ExportsWithVersionsOrJobs) IndexExports(CatalogSnapshot snapshot)
    {
        var files = snapshot.Files.Select(Match).ToArray();
        var exportsWithVersionsOrJobs = files.Where(file => file.Version is not null)
            .Select(file => file.ExportId)
            .Concat(snapshot.ExportJobs.Select(job => job.ExportId))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var ids = files.Select(file => file.ExportId).OfType<string>()
            .Union(exportsWithVersionsOrJobs, StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return (ids, exportsWithVersionsOrJobs);
    }

    public async Task<ExportResponse?> GetAsync(string exportId, string baseUrl, CancellationToken cancellationToken)
    {
        var snapshot = await CaptureSnapshotAsync(exportId, cancellationToken).ConfigureAwait(false);
        var state = await LoadStateAsync(exportId, snapshot, cancellationToken).ConfigureAwait(false);
        return state is null
            ? null
            : await DescribeDetailAsync(state, baseUrl, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<CatalogSnapshot> CaptureSnapshotAsync(string? subFolder, CancellationToken cancellationToken)
        => new(
            await ListFilesAsync(subFolder, cancellationToken).ConfigureAwait(false),
            await ExportJobsAsync(cancellationToken).ConfigureAwait(false));

    internal Task<ExportUnpublishedMarker?> TryReadUnpublishedMarkerAsync(
        string exportId, CancellationToken cancellationToken)
    {
        var store = ExportStore.Create(storage, options.Value, exportId);
        return TryReadDocumentAsync(exportId, ExportStore.UnpublishedFileName, () => store.ReadUnpublishedAsync(cancellationToken));
    }

    // Unpublishing writes a durable fence before removing the pointer so an in-flight job cannot
    // republish and a different Layer cannot later claim the same Export id; Versions stay for audit.
    public async Task<bool> UnpublishAsync(string exportId, CancellationToken cancellationToken)
    {
        var store = ExportStore.Create(storage, options.Value, exportId);
        var (serviceId, layerId) = await ResolveSourceIdentityAsync(store, exportId, cancellationToken).ConfigureAwait(false);
        await store.WriteUnpublishedAsync(
            new ExportUnpublishedMarker
            {
                ExportId = exportId,
                ServiceId = serviceId,
                LayerId = layerId,
                UnpublishedAt = DateTimeOffset.UtcNow
            },
            cancellationToken).ConfigureAwait(false);
        if (publicRevocation is not null)
        {
            await publicRevocation.RevokeUnpublishedAsync(exportId, changeId: null, cancellationToken).ConfigureAwait(false);
        }

        return await storage.DeleteAsync(store.PointerKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> IsHeldByAnotherLayerAsync(
        string exportId, ExportLayerOwnership ownership, CancellationToken cancellationToken)
    {
        var store = ExportStore.Create(storage, options.Value, exportId);
        if (await FindReadableVersionAsync(store, exportId, cancellationToken).ConfigureAwait(false) is { } version)
        {
            return await ownership.IsFromAnotherLayerAsync(store, version, cancellationToken).ConfigureAwait(false);
        }

        var (serviceId, datasetId) = await ReadUnpublishedSourceAsync(store, exportId, cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrEmpty(serviceId) && ownership.IsFromAnotherDataset(serviceId, datasetId);
    }

    internal async Task<(string ServiceId, string LayerId)> ResolveSourceIdentityAsync(
        ExportStore store, string exportId, CancellationToken cancellationToken)
        => await FindReadableVersionAsync(store, exportId, cancellationToken).ConfigureAwait(false) is { } version
            ? (version.SourceLayer.Service, version.SourceLayer.Layer)
            : await ReadUnpublishedSourceAsync(store, exportId, cancellationToken).ConfigureAwait(false);

    private async Task<ExportVersion?> FindReadableVersionAsync(
        ExportStore store, string exportId, CancellationToken cancellationToken)
    {
        var pointer = await TryReadDocumentAsync(
            exportId, ExportStore.PointerFileName, () => store.ReadPointerAsync(cancellationToken)).ConfigureAwait(false);
        var version = pointer is not null
            ? await TryReadDocumentAsync(
                pointer.ExportId,
                $"{pointer.Version}/{ExportCollectionDocument.FileName}",
                () => store.ReadCollectionAsync(pointer, cancellationToken)).ConfigureAwait(false)
            : null;
        return version ?? await TryReadDocumentAsync(
            exportId, ExportCollectionDocument.FileName, () => store.FindAnyStoredVersionAsync(cancellationToken)).ConfigureAwait(false);
    }

    private async Task<(string ServiceId, string LayerId)> ReadUnpublishedSourceAsync(
        ExportStore store, string exportId, CancellationToken cancellationToken)
    {
        var existing = await TryReadDocumentAsync(
            exportId, ExportStore.UnpublishedFileName, () => store.ReadUnpublishedAsync(cancellationToken)).ConfigureAwait(false);
        return existing is not null ? (existing.ServiceId, existing.LayerId) : (string.Empty, string.Empty);
    }

    private async Task<T?> TryReadDocumentAsync<T>(
        string exportId, string documentName, Func<Task<T?>> read)
        where T : class
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            LogUnreadableDocument(logger, exportId, documentName, ex);
            return null;
        }
    }

    internal static ExportResponse DescribeSummary(ExportState state, string baseUrl)
    {
        var versions = state.Current is null ? [] : new[] { Version(state.Current, baseUrl) };
        return BuildResponse(state.ExportId, state, (baseUrl, versions));
    }

    internal async Task<ExportResponse> DescribeDetailAsync(
        ExportState state, string baseUrl, CancellationToken cancellationToken)
    {
        var versions = await LoadVersionsAsync(state, baseUrl, cancellationToken).ConfigureAwait(false);
        return BuildResponse(state.ExportId, state, (baseUrl, versions));
    }

    internal async Task<ExportState?> LoadStateAsync(
        string exportId, CatalogSnapshot snapshot, CancellationToken cancellationToken)
    {
        var store = ExportStore.Create(storage, options.Value, exportId);
        var current = await ReadCurrentAsync(store, exportId, cancellationToken).ConfigureAwait(false);
        var versionIds = snapshot.Files.Select(Match).Where(match => match.ExportId == exportId && match.Version is not null)
            .Select(match => match.Version!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .TakeLast(MaxVersionsReturned).ToList();
        var exportJobs = snapshot.ExportJobs.Where(candidate => candidate.ExportId == exportId).ToList();
        var job = exportJobs.MaxBy(candidate => candidate.StartedAt);
        if (current is null && versionIds.Count == 0 && job is null)
        {
            return null;
        }

        var currentVersion = current is null ? null : new PublishedVersion(current, PublisherOf(exportJobs, current));
        var publicDelivery = await CurrentPublicDeliveryAsync(exportId, currentVersion, cancellationToken).ConfigureAwait(false);
        return new ExportState
        {
            ExportId = exportId,
            Store = store,
            Current = current,
            VersionIds = versionIds,
            Job = job,
            SourceJob = SourceJob(exportJobs, current, versionIds),
            PublicDelivery = publicDelivery
        };
    }

    // The source is the Layer the Versions were made from: the job that published the current Version, else the
    // newest job that published one. Only an Export without Versions takes its source from the newest job.
    private static TileOperationProgress? SourceJob(
        IReadOnlyList<TileOperationProgress> exportJobs, ExportVersion? current, List<string> versionIds)
    {
        return PublisherOf(exportJobs, current)
            ?? exportJobs.Where(candidate => candidate.PublishedExportVersion is not null).MaxBy(candidate => candidate.StartedAt)
            ?? (current is null && versionIds.Count == 0 ? exportJobs.MaxBy(candidate => candidate.StartedAt) : null);
    }

    private static TileOperationProgress? PublisherOf(IReadOnlyList<TileOperationProgress> exportJobs, ExportVersion? current)
        => current is null
            ? null
            : exportJobs.FirstOrDefault(candidate => candidate.PublishedExportVersion?.Version == current.Version);

    private async Task<ExportVersion?> ReadCurrentAsync(
        ExportStore store, string exportId, CancellationToken cancellationToken)
    {
        var pointer = await TryReadDocumentAsync(
            exportId, ExportStore.PointerFileName, () => store.ReadPointerAsync(cancellationToken)).ConfigureAwait(false);
        return pointer?.ExportId == exportId
            ? await TryReadDocumentAsync(
                pointer.ExportId,
                $"{pointer.Version}/{ExportCollectionDocument.FileName}",
                () => store.ReadCollectionAsync(pointer, cancellationToken)).ConfigureAwait(false)
            : null;
    }

    // The promoted record is the durable answer for a Version that is public: job history expires and a
    // revocation deletes the record but leaves the job. The job's delivery explains why a Version is not public.
    private async Task<PublicExportDeliveryStatus?> CurrentPublicDeliveryAsync(
        string exportId, PublishedVersion? current, CancellationToken cancellationToken)
    {
        var delivery = current?.Publisher?.PublishedExportVersion?.Public;
        if (publicState is null || current is null)
        {
            return delivery;
        }

        var promoted = await publicState.GetPromotedAsync(exportId, cancellationToken).ConfigureAwait(false);
        if (promoted is not null && !promoted.IsPendingCopy && promoted.Version == current.Version.Version)
        {
            return PublicExportPromoter.DeliveryOf(promoted);
        }

        return delivery?.Status is PublicExportDeliveryStatus.Promoted or PublicExportDeliveryStatus.PromotedUnreadable
            ? new PublicExportDeliveryStatus(PublicExportDeliveryStatus.StaysSignedIn) { Reason = PublicCopyWithdrawnReason }
            : delivery;
    }

    private sealed record PublishedVersion(ExportVersion Version, TileOperationProgress? Publisher);

    private static ExportResponse BuildResponse(
        string exportId, ExportState state, (string BaseUrl, IReadOnlyList<ExportVersionResponse> Versions) detail)
    {
        var publicDelivery = state.PublicDelivery;
        var isPublic = publicDelivery?.Status == PublicExportDeliveryStatus.Promoted && !string.IsNullOrWhiteSpace(publicDelivery.CollectionUrl);
        return new()
        {
            Id = exportId,
            Title = state.Current?.Title ?? exportId,
            Status = Status(state.Current, state.VersionIds, state.Job),
            Source = Source(state.Current, state.SourceJob),
            CurrentVersion = state.Current?.Version,
            UpdatedAt = state.Current?.PublishedAt,
            CollectionUrl = state.Current is null
                ? null
                : FileUrl(detail.BaseUrl, exportId, VersionFilePath(state.Current.Version, ExportCollectionDocument.FileName)),
            PublicUrl = isPublic ? publicDelivery!.CollectionUrl : null,
            NotPublicReason = isPublic ? null : publicDelivery?.Reason ?? NotPublicReason,
            JobId = state.Job?.JobId,
            Message = Message(state.Job),
            Versions = detail.Versions
        };
    }

    private async Task<IReadOnlyList<ExportVersionResponse>> LoadVersionsAsync(
        ExportState state, string baseUrl, CancellationToken cancellationToken)
    {
        var described = new List<ExportVersionResponse>();
        foreach (var versionId in state.VersionIds.Where(id => id != state.Current?.Version))
        {
            var version = await TryReadDocumentAsync(
                state.ExportId,
                $"{versionId}/{ExportCollectionDocument.FileName}",
                () => state.Store.ReadVersionAsync(versionId, cancellationToken)).ConfigureAwait(false);
            described.AddRange(version is null ? [] : [Version(version, baseUrl)]);
        }

        described.AddRange(state.Current is null ? [] : [Version(state.Current, baseUrl)]);
        return described;
    }

    internal static ExportVersionResponse Version(ExportVersion version, string baseUrl)
        => new()
        {
            Version = version.Version,
            CreatedAt = version.PublishedAt,
            FeatureCount = version.Capture.FeatureCount,
            IsPartOfLayer = version.IsPartOfLayer ? true : null,
            Artifacts =
            [
                new ExportArtifactResponse("collection", FileUrl(baseUrl, version.ExportId, VersionFilePath(version.Version, ExportCollectionDocument.FileName)), null),
                new ExportArtifactResponse("geoparquet", FileUrl(baseUrl, version.ExportId, VersionFilePath(version.Version, version.Artifacts.Geoparquet.Href)), version.Artifacts.Geoparquet.Bytes),
                new ExportArtifactResponse("pmtiles", FileUrl(baseUrl, version.ExportId, VersionFilePath(version.Version, version.Artifacts.Pmtiles.Href)), version.Artifacts.Pmtiles.Bytes)
            ]
        };

    private static string VersionFilePath(string version, string fileName)
        => $"{Uri.EscapeDataString(version)}/{Uri.EscapeDataString(fileName)}";

    internal static string Status(ExportVersion? current, List<string> versionIds, TileOperationProgress? job)
    {
        if (job?.Status is OperationStatus.Queued or OperationStatus.Processing)
        {
            return ExportResponse.Running;
        }

        if (current is not null)
        {
            return ExportResponse.Ready;
        }

        if (versionIds.Count > 0)
        {
            return ExportResponse.Unpublished;
        }

        return job?.Status == OperationStatus.Cancelled ? ExportResponse.Cancelled : ExportResponse.Failed;
    }

    internal static string? Message(TileOperationProgress? job) => job?.Status switch
    {
        OperationStatus.Failed => job.ErrorMessage,
        OperationStatus.Cancelled => job.ErrorMessage ?? CancelledMessage,
        _ => null
    };

    private static ExportSourceRequest Source(ExportVersion? current, TileOperationProgress? job) => new()
    {
        Kind = "layer",
        ServiceId = job?.ServiceId ?? current?.SourceLayer.Service,
        LayerId = job?.LayerId,
        Name = current?.SourceLayer.Title ?? current?.SourceLayer.Layer
    };

    private static string FileUrl(string baseUrl, string exportId, string versionFilePath)
        => $"{baseUrl}/api/v1/exports/{Uri.EscapeDataString(exportId)}/{versionFilePath}";

    private async Task<IReadOnlyList<TileOperationProgress>> ExportJobsAsync(CancellationToken cancellationToken)
    {
        var all = await jobs.ListAsync(TileOperationListScope.All, cancellationToken).ConfigureAwait(false);
        return [.. all.Where(job => job.Operation == TileCacheExecutionSpecBuilder.ExportOperation && job.ExportId is not null)];
    }

    // Listing prefixes the provider's own key prefix, so it takes the folder below it.
    private Task<IReadOnlyList<CloudFile>> ListFilesAsync(string? subFolder, CancellationToken cancellationToken)
        => storage.ListFilesAsync(ExportStore.ListFolder(options.Value, subFolder), int.MaxValue, includeMetadata: false, cancellationToken);

    private static (string? ExportId, string? Version) Match(CloudFile file)
    {
        var match = ExportFilePattern().Match(file.FileId);
        match = match.Success ? match : ExportFilePattern().Match(file.StoragePath);
        if (!match.Success)
        {
            return (null, null);
        }

        return (match.Groups["id"].Value, match.Groups["version"].Success ? match.Groups["version"].Value : null);
    }

    [GeneratedRegex(@"(?:^|/)exports/(?<id>[a-z0-9][a-z0-9-]{2,63})/(?:current\.json|(?<version>[A-Za-z0-9][A-Za-z0-9-]{0,95})/collection\.json)$", RegexOptions.CultureInvariant)]
    private static partial Regex ExportFilePattern();

    [LoggerMessage(
        EventId = 10345,
        Level = LogLevel.Warning,
        Message = "Export '{ExportId}' has an unreadable {DocumentName}; treating it as absent.")]
    private static partial void LogUnreadableDocument(
        ILogger logger,
        string exportId,
        string documentName,
        Exception exception);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Infrastructure.Monitoring;

internal sealed record LayerSourceDriftEntry(int StorageLayerId, string LayerName)
{
    public string? QualifiedTableName { get; init; }

    public bool SourceMissing { get; init; }

    public IReadOnlyList<string> ChangedColumns { get; init; } = [];
}

internal sealed record LayerSourceDriftScanResult(IReadOnlyList<LayerSourceDriftEntry> DriftedLayers)
{
    public bool Truncated { get; init; }

    public int FailedLayerChecks { get; init; }

    public IReadOnlyList<int> UncheckedLayerIds { get; init; } = [];

    public DateTimeOffset? OldestObservedAt { get; init; }
}

internal interface ILayerSourceDriftProbe
{
    Task<LayerSourceDriftScanResult> ScanAsync(CancellationToken cancellationToken);
}

internal sealed partial class LayerValidationSourceDriftProbe(
    IMetadataV2GraphProvider graphProvider,
    LayerValidationService validationService,
    LayerSourceDriftSweep sweep) : ILayerSourceDriftProbe
{
    public ILogger<LayerValidationSourceDriftProbe>? Logger { get; init; }

    internal const int MaxLayersPerPass = 200;
    private const int MaxConcurrentConnections = 4;

    internal static readonly TimeSpan PassTimeLimit = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan LayerTimeLimit = TimeSpan.FromSeconds(10);

    internal ILayerSourceChangeLog? SourceChangeLog { get; init; }

    private static readonly HashSet<string> DriftCheckCodes = new(StringComparer.Ordinal)
    {
        "storage-table",
        LayerValidationService.SqlQueryCheckCode,
        "primary-key-column",
        "geometry-column",
        "attributes-column",
        "layer-discriminator-column",
        "declared-field",
    };

    public async Task<LayerSourceDriftScanResult> ScanAsync(CancellationToken cancellationToken)
    {
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var bindings = snapshot.Index.StorageBindingsByStorageLayerId;
        var layerIds = bindings.Keys.Where(snapshot.Index.RoutablePublicationsByStorageLayerId.ContainsKey).Order().ToArray();

        // A caller that arrives during another caller's pass reads the results so far instead of queueing behind it.
        if (sweep.TryBeginPass())
        {
            try
            {
                sweep.ForgetLayersExcept(layerIds.ToHashSet());
                await InspectNextLayersAsync(layerIds, bindings, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                sweep.EndPass();
            }
        }

        var summary = sweep.Summarize(layerIds);
        return await MergeRecordedSourceChangesAsync(summary, (snapshot, layerIds), cancellationToken).ConfigureAwait(false);
    }

    private async Task<LayerSourceDriftScanResult> MergeRecordedSourceChangesAsync(
        LayerSourceDriftScanResult summary,
        (MetadataV2GraphSnapshot Snapshot, int[] LayerIds) scope,
        CancellationToken cancellationToken)
    {
        if (SourceChangeLog is null || scope.LayerIds.Length == 0)
        {
            return summary;
        }

        var (recorded, readFailed) = await TryListRecordedChangesAsync(scope.LayerIds, cancellationToken).ConfigureAwait(false);
        if (readFailed)
        {
            return summary with { FailedLayerChecks = summary.FailedLayerChecks + 1 };
        }

        if (recorded.Count == 0)
        {
            return summary;
        }

        var byLayer = summary.DriftedLayers.ToDictionary(static entry => entry.StorageLayerId);
        foreach (var change in recorded.Where(change => !IsClearedByCleanSweep(change)))
        {
            MergeRecordedChange(byLayer, scope.Snapshot, change);
        }

        return summary with
        {
            DriftedLayers = byLayer.Values.OrderBy(static entry => entry.StorageLayerId).ToArray(),
        };
    }

    private async Task<(IReadOnlyList<LayerSourceChange> Changes, bool Failed)> TryListRecordedChangesAsync(
        int[] layerIds,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await SourceChangeLog!.ListAsync(layerIds, cancellationToken).ConfigureAwait(false), false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogRecordedChangesReadFailed(Logger ?? NullLogger<LayerValidationSourceDriftProbe>.Instance, ex);
            return ([], true);
        }
    }

    private bool IsClearedByCleanSweep(LayerSourceChange change)
        => sweep.GetCheck(change.StorageLayerId) is { Conclusive: true, Drift: null, ObservedAt: { } observedAt }
            && observedAt > change.DetectedAt;

    private static void MergeRecordedChange(
        Dictionary<int, LayerSourceDriftEntry> byLayer,
        MetadataV2GraphSnapshot snapshot,
        LayerSourceChange change)
    {
        if (!snapshot.Index.StorageBindingsByStorageLayerId.TryGetValue(change.StorageLayerId, out var binding))
        {
            return;
        }

        if (byLayer.TryGetValue(change.StorageLayerId, out var existing))
        {
            byLayer[change.StorageLayerId] = existing with
            {
                SourceMissing = existing.SourceMissing || change.SourceMissing,
                ChangedColumns = MergeColumns(existing.ChangedColumns, change.Columns),
            };
            return;
        }

        var layerName = snapshot.ResolveStorageResource(change.StorageLayerId).Resource?.Metadata.Name
            ?? binding.Locator
            ?? $"layer:{change.StorageLayerId}";
        var qualifiedTable = binding.StorageType == MetadataV2StorageType.SqlQuery
            ? null
            : FormatQualifiedTableFromBinding(binding);
        byLayer[change.StorageLayerId] = new LayerSourceDriftEntry(change.StorageLayerId, layerName)
        {
            QualifiedTableName = qualifiedTable,
            SourceMissing = change.SourceMissing,
            ChangedColumns = MergeColumns([], change.Columns),
        };
    }

    private static string[] MergeColumns(IEnumerable<string> first, IEnumerable<string> second)
        => first
            .Concat(second)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? FormatQualifiedTableFromBinding(MetadataV2StorageBinding binding)
    {
        var (schema, table) = binding.ResolveRelationalTable();
        return FormatQualifiedTable(schema, table);
    }

    private async Task InspectNextLayersAsync(
        int[] layerIds,
        IReadOnlyDictionary<int, MetadataV2StorageBinding> bindings,
        CancellationToken cancellationToken)
    {
        using var passLimit = new CancellationTokenSource(PassTimeLimit, sweep.Clock);
        using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, passLimit.Token);
        var ordered = sweep.LeastRecentlyInspectedFirst(layerIds);
        var groups = ordered
            .GroupBy(id => bindings[id].ConnectionId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var context = new DriftPassContext
        {
            PassLimit = passLimit,
            PassToken = pass.Token,
            CallerToken = cancellationToken,
        };
        await Parallel.ForEachAsync(
            groups,
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentConnections, CancellationToken = cancellationToken },
            async (group, _) => await InspectConnectionGroupAsync(group, context).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    private async Task InspectConnectionGroupAsync(
        IGrouping<string, int> group,
        DriftPassContext context)
    {
        var connectionId = group.Key.Length == 0 ? null : group.Key;
        foreach (var layerId in group)
        {
            if (sweep.IsAwaitingRetry(connectionId))
            {
                sweep.RecordSkipped(layerId);
                continue;
            }

            if (Interlocked.Increment(ref context.Inspected) > MaxLayersPerPass)
            {
                return;
            }

            var check = await InspectLayerAsync(layerId, connectionId, context.PassToken).ConfigureAwait(false);
            context.CallerToken.ThrowIfCancellationRequested();
            if (context.PassLimit.IsCancellationRequested && !check.Conclusive)
            {
                return;
            }

            sweep.RecordInspection(layerId, check);
        }
    }

    private sealed class DriftPassContext
    {
        public int Inspected;

        public required CancellationTokenSource PassLimit { get; init; }

        public required CancellationToken PassToken { get; init; }

        public required CancellationToken CallerToken { get; init; }
    }

    private async Task<LayerSourceDriftCheck> InspectLayerAsync(
        int storageLayerId,
        string? connectionId,
        CancellationToken passToken)
    {
        using var layerLimit = new CancellationTokenSource(LayerTimeLimit, sweep.Clock);
        using var layer = CancellationTokenSource.CreateLinkedTokenSource(passToken, layerLimit.Token);
        try
        {
            var validation = await validationService.ValidateLayerAsync(storageLayerId, layer.Token)
                .ConfigureAwait(false);
            return ClassifyValidationResult(validation, connectionId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var logger = Logger ?? NullLogger<LayerValidationSourceDriftProbe>.Instance;
            if (layerLimit.IsCancellationRequested)
            {
                sweep.PostponeConnection(connectionId);
                LogLayerCheckFailed(logger, storageLayerId, ex);
            }
            else if (ex is OperationCanceledException && passToken.IsCancellationRequested)
            {
                LogLayerCheckCancelled(logger, storageLayerId, ex);
            }
            else
            {
                LogLayerCheckFailed(logger, storageLayerId, ex);
            }

            return LayerSourceDriftCheck.Inconclusive;
        }
    }

    private LayerSourceDriftCheck ClassifyValidationResult(
        ResourceValidationResult<LayerValidationResponse> validation,
        string? connectionId)
    {
        if (!validation.IsValid || validation.Resource is null)
        {
            return LayerSourceDriftCheck.Inconclusive;
        }

        if (HasError(validation.Resource, LayerValidationService.ConnectionCheckCode))
        {
            sweep.PostponeConnection(connectionId);
            return LayerSourceDriftCheck.Inconclusive;
        }

        if (HasError(validation.Resource, LayerValidationService.TableDiscoveryCheckCode))
        {
            return LayerSourceDriftCheck.Inconclusive;
        }

        return new LayerSourceDriftCheck(ToDriftEntry(validation.Resource));
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Layer source drift check failed for storage layer {StorageLayerId}; marking check inconclusive.")]
    private static partial void LogLayerCheckFailed(ILogger logger, int storageLayerId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Layer source drift check cancelled for storage layer {StorageLayerId}; marking check inconclusive.")]
    private static partial void LogLayerCheckCancelled(ILogger logger, int storageLayerId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Recorded layer source changes could not be read; reporting a partial layer source drift scan.")]
    private static partial void LogRecordedChangesReadFailed(ILogger logger, Exception exception);

    private static bool HasError(LayerValidationResponse response, string code)
        => response.Checks.Any(check =>
            string.Equals(check.Severity, "error", StringComparison.OrdinalIgnoreCase)
            && string.Equals(check.Code, code, StringComparison.Ordinal));

    private static LayerSourceDriftEntry? ToDriftEntry(LayerValidationResponse response)
    {
        var driftErrors = response.Checks
            .Where(static check =>
                string.Equals(check.Severity, "error", StringComparison.OrdinalIgnoreCase)
                && DriftCheckCodes.Contains(check.Code))
            .ToArray();
        if (driftErrors.Length == 0)
        {
            return null;
        }

        var sourceMissing = driftErrors.Any(IsSourceUnreadableCheck);
        var changedColumns = driftErrors
            .Where(static check => !IsSourceUnreadableCheck(check))
            .Select(static check => check.Expected)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var isSqlQuery = response.Checks.Any(static check =>
            string.Equals(check.Code, LayerValidationService.SqlQueryCheckCode, StringComparison.Ordinal));
        var qualifiedTable = isSqlQuery ? null : FormatQualifiedTable(response.StorageSchema, response.StorageTable);

        return new LayerSourceDriftEntry(response.StorageLayerId, response.LayerName)
        {
            QualifiedTableName = qualifiedTable,
            SourceMissing = sourceMissing,
            ChangedColumns = changedColumns,
        };
    }

    private static bool IsSourceUnreadableCheck(LayerValidationCheck check)
        => string.Equals(check.Code, "storage-table", StringComparison.Ordinal)
            || string.Equals(check.Code, LayerValidationService.SqlQueryCheckCode, StringComparison.Ordinal);

    private static string? FormatQualifiedTable(string? schema, string? table)
    {
        if (string.IsNullOrWhiteSpace(table))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(schema) ? table : $"{schema}.{table}";
    }
}

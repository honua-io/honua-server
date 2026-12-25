// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Admin.Services;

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
}

internal interface ILayerSourceDriftProbe
{
    Task<LayerSourceDriftScanResult> ScanAsync(CancellationToken cancellationToken);
}

internal sealed class LayerValidationSourceDriftProbe(
    IMetadataV2GraphProvider graphProvider,
    LayerValidationService validationService,
    LayerSourceDriftSweep sweep) : ILayerSourceDriftProbe
{
    internal const int MaxLayersPerPass = 200;

    internal static readonly TimeSpan PassTimeLimit = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan LayerTimeLimit = TimeSpan.FromSeconds(10);

    private static readonly HashSet<string> DriftCheckCodes = new(StringComparer.Ordinal)
    {
        "storage-table",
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

        return sweep.Summarize(layerIds);
    }

    private async Task InspectNextLayersAsync(
        int[] layerIds,
        IReadOnlyDictionary<int, MetadataV2StorageBinding> bindings,
        CancellationToken cancellationToken)
    {
        using var passLimit = new CancellationTokenSource(PassTimeLimit, sweep.Clock);
        using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, passLimit.Token);
        var inspected = 0;
        foreach (var layerId in sweep.LeastRecentlyInspectedFirst(layerIds))
        {
            var connectionId = bindings[layerId].ConnectionId;
            if (sweep.IsAwaitingRetry(connectionId))
            {
                sweep.RecordSkipped(layerId);
                continue;
            }

            if (inspected == MaxLayersPerPass)
            {
                continue;
            }

            var check = await InspectLayerAsync(layerId, connectionId, pass.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (passLimit.IsCancellationRequested && !check.Conclusive)
            {
                return;
            }

            sweep.RecordInspection(layerId, check);
            inspected++;
        }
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
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (layerLimit.IsCancellationRequested)
            {
                sweep.PostponeConnection(connectionId);
            }

            return LayerSourceDriftCheck.Inconclusive;
        }
    }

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

        var sourceMissing = driftErrors.Any(static check =>
            string.Equals(check.Code, "storage-table", StringComparison.Ordinal));
        var changedColumns = driftErrors
            .Where(static check => !string.Equals(check.Code, "storage-table", StringComparison.Ordinal))
            .Select(static check => check.Expected)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var qualifiedTable = FormatQualifiedTable(response.StorageSchema, response.StorageTable);

        return new LayerSourceDriftEntry(response.StorageLayerId, response.LayerName)
        {
            QualifiedTableName = qualifiedTable,
            SourceMissing = sourceMissing,
            ChangedColumns = changedColumns,
        };
    }

    private static string? FormatQualifiedTable(string? schema, string? table)
    {
        if (string.IsNullOrWhiteSpace(table))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(schema) ? table : $"{schema}.{table}";
    }
}

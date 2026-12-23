// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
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
}

internal interface ILayerSourceDriftProbe
{
    Task<LayerSourceDriftScanResult> ScanAsync(CancellationToken cancellationToken);
}

internal sealed class LayerValidationSourceDriftProbe(
    IMetadataV2GraphProvider graphProvider,
    LayerValidationService validationService) : ILayerSourceDriftProbe
{
    internal const int MaxLayersPerPass = 200;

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
        var layerIds = snapshot.Index.StorageBindingsByStorageLayerId.Keys
            .OrderBy(static id => id)
            .ToArray();
        var truncated = layerIds.Length > MaxLayersPerPass;
        var limit = Math.Min(layerIds.Length, MaxLayersPerPass);

        var drifted = new List<LayerSourceDriftEntry>();
        var failedChecks = 0;

        for (var i = 0; i < limit; i++)
        {
            var entry = await InspectLayerAsync(layerIds[i], cancellationToken).ConfigureAwait(false);
            if (entry.Failed)
            {
                failedChecks++;
                continue;
            }

            if (entry.Drift is { } drift)
            {
                drifted.Add(drift);
            }
        }

        return new LayerSourceDriftScanResult(drifted)
        {
            Truncated = truncated,
            FailedLayerChecks = failedChecks,
        };
    }

    private async Task<(LayerSourceDriftEntry? Drift, bool Failed)> InspectLayerAsync(
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        try
        {
            var validation = await validationService.ValidateLayerAsync(storageLayerId, cancellationToken)
                .ConfigureAwait(false);
            if (!validation.IsValid || validation.Resource is null)
            {
                return (null, false);
            }

            return (ToDriftEntry(validation.Resource), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, true);
        }
    }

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

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Infrastructure.Rendering;
using Honua.Server.Features.Styling.Sld;

namespace Honua.Server.Features.Styling;

internal sealed partial class OgcStyleProjection
{
    public async Task<OgcLayerStyleRevision?> GetLayerStyleRevisionAsync(int storageLayerId, CancellationToken cancellationToken = default)
    {
        var version = await _styleCatalog.GetLayerStyleWriteVersionAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        if (version is null)
        {
            return null;
        }

        var stored = await _styleCatalog.GetLayerStyleAsync(storageLayerId, cancellationToken).ConfigureAwait(false);
        return new OgcLayerStyleRevision(version.Value, stored?.MapLibreStyleJson);
    }

    public async Task<OgcStyleUpdateResult> UpdateLayerStyleAsync(
        OgcLayerStyleWrite write,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(write.MapLibreStyleJson);
        ArgumentNullException.ThrowIfNull(write.Options);

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Index.ResourcesByStorageLayerId.TryGetValue(write.StorageLayerId, out var resource) && resource is not null
            ? await WriteLayerMapLibreAsync(resource, write, cancellationToken).ConfigureAwait(false)
            : LayerNotFound();
    }

    private async Task<OgcStyleUpdateResult> WriteLayerMapLibreAsync(
        MetadataV2Object resource,
        OgcLayerStyleWrite write,
        CancellationToken cancellationToken)
    {
        var (storageLayerId, mapLibreStyleJson, options) = write;
        if (!TryValidateStandaloneMapLibre(mapLibreStyleJson, options.Strict, out var validationError))
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, validationError);
        }

        JsonElement parsed;
        try
        {
            using var document = JsonDocument.Parse(mapLibreStyleJson);
            parsed = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, "MapLibre style is not valid JSON.");
        }

        var result = await StoreLayerStyleAsync(
            resource,
            new LayerStyleDocument { LayerId = storageLayerId, MapLibreStyle = parsed, ExpectedVersion = options.ExpectedVersion },
            cancellationToken).ConfigureAwait(false);

        var warnings = CombineWarnings(null, result.UnsupportedSymbolizers);

        return result.Status switch
        {
            LayerStyleUpdateStatus.Updated => new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null, warnings)
            {
                StorageLayerId = storageLayerId,
            },
            LayerStyleUpdateStatus.NotFound => LayerNotFound(),
            LayerStyleUpdateStatus.PreconditionFailed => StaleWrite(),
            _ => new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, result.ErrorMessage ?? "MapLibre style is invalid.", warnings)
        };
    }

    private static OgcStyleUpdateResult LayerNotFound() =>
        new(OgcStyleUpdateStatus.NotFound, "The layer no longer exists.");

    private static string[]? FormatUnsupportedWarnings(
        IReadOnlyList<UnsupportedSymbolizerInfo> conversion,
        IReadOnlyList<UnsupportedSymbolizerInfo> merge)
    {
        if (conversion.Count == 0 && merge.Count == 0)
        {
            return null;
        }

        return conversion.Concat(merge)
            .Select(u => $"{u.Code} ({u.SymbolizerType}): {u.Guidance}")
            .ToArray();
    }

    private static string[]? CombineWarnings(
        string[]? first,
        IReadOnlyList<UnsupportedSymbolizerInfo>? second)
    {
        if (second is not { Count: > 0 })
        {
            return first;
        }

        var combined = new List<string>();
        if (first is { Length: > 0 })
        {
            combined.AddRange(first);
        }

        foreach (var item in second)
        {
            var formatted = $"{item.Code} ({item.SymbolizerType}): {item.Guidance}";
            if (!combined.Contains(formatted, StringComparer.Ordinal))
            {
                combined.Add(formatted);
            }
        }

        return combined.Count == 0 ? null : combined.ToArray();
    }

    private static string[]? FormatSldDiagnostics(
        List<string> skippedDiagnostics,
        SldConversionDiagnostic[] exportDiagnostics)
    {
        if (skippedDiagnostics.Count == 0 && exportDiagnostics.Length == 0)
        {
            return null;
        }

        var formatted = new List<string>(skippedDiagnostics.Count + exportDiagnostics.Length);
        formatted.AddRange(skippedDiagnostics);
        foreach (var diagnostic in exportDiagnostics)
        {
            var scope = string.IsNullOrWhiteSpace(diagnostic.RuleName)
                ? diagnostic.Construct
                : $"{diagnostic.Construct} [{diagnostic.RuleName}]";
            formatted.Add($"{diagnostic.Severity} ({scope}): {diagnostic.Message}");
        }

        return formatted.ToArray();
    }

    private static MapLibreStyleLayer[] DeserializeSupportedSldLayers(
        JsonElement layersElement,
        List<string> diagnostics)
    {
        var layers = new List<MapLibreStyleLayer>();
        foreach (var layerElement in layersElement.EnumerateArray())
        {
            if (layerElement.ValueKind != JsonValueKind.Object
                || !layerElement.TryGetProperty("type", out var typeElement)
                || typeElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            try
            {
                var layer = JsonSerializer.Deserialize(
                    layerElement.GetRawText(),
                    MapLibreStyleJsonContext.Default.MapLibreStyleLayer);
                if (layer is not null)
                {
                    layers.Add(layer);
                }
            }
            catch (JsonException)
            {
                var layerId = layerElement.TryGetProperty("id", out var idElement)
                    && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;
                var label = string.IsNullOrWhiteSpace(layerId) ? "layer" : $"layer '{layerId}'";
                diagnostics.Add($"Warning (MapLibreLayer): Skipped {label} because it could not be serialized to SLD.");
            }
        }

        return [.. layers];
    }
}

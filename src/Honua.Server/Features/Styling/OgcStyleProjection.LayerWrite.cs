// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;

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
        int storageLayerId,
        string mapLibreStyleJson,
        OgcStyleWriteOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mapLibreStyleJson);
        ArgumentNullException.ThrowIfNull(options);

        var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Index.ResourcesByStorageLayerId.TryGetValue(storageLayerId, out var resource) && resource is not null
            ? await WriteLayerMapLibreAsync(resource, storageLayerId, mapLibreStyleJson, options, cancellationToken).ConfigureAwait(false)
            : LayerNotFound();
    }

    private async Task<OgcStyleUpdateResult> WriteLayerMapLibreAsync(
        MetadataV2Object resource,
        int storageLayerId,
        string mapLibreStyleJson,
        OgcStyleWriteOptions options,
        CancellationToken cancellationToken)
    {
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

        return result.Status switch
        {
            LayerStyleUpdateStatus.Updated => new OgcStyleUpdateResult(OgcStyleUpdateStatus.Updated, null)
            {
                StorageLayerId = storageLayerId,
            },
            LayerStyleUpdateStatus.NotFound => LayerNotFound(),
            LayerStyleUpdateStatus.PreconditionFailed => StaleWrite(),
            _ => new OgcStyleUpdateResult(OgcStyleUpdateStatus.Invalid, result.ErrorMessage ?? "MapLibre style is invalid.")
        };
    }

    private static OgcStyleUpdateResult LayerNotFound() =>
        new(OgcStyleUpdateStatus.NotFound, "The layer no longer exists.");
}

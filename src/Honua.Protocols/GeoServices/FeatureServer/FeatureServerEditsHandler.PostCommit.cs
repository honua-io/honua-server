// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerEditsHandler
{
    private static readonly TimeSpan PostCommitSideEffectTimeout = TimeSpan.FromSeconds(10);

    private async Task InvalidateLayerAfterUnknownCommitAsync(string serviceId, int layerId)
    {
        using var invalidationCts = new CancellationTokenSource(PostCommitSideEffectTimeout);
        try
        {
            await _mutationEventService.InvalidateLayerAsync(serviceId, layerId, invalidationCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (invalidationCts.IsCancellationRequested)
        {
            FeatureServerLog.PostCommitSideEffectsTimedOut(_logger, serviceId, layerId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FeatureServerLog.PostCommitCacheInvalidationFailed(_logger, serviceId, layerId, ex);
        }
    }

    private async Task InvalidateAmbientLayersAfterUnknownCommitAsync(AmbientFeatureEditTransaction ambient)
    {
        var seen = new HashSet<(string ServiceId, int LayerId)>();
        foreach (var target in ambient.InvalidatedLayers)
        {
            if (seen.Add(target))
            {
                await InvalidateLayerAfterUnknownCommitAsync(target.ServiceId, target.LayerId).ConfigureAwait(false);
            }
        }

        ambient.InvalidatedLayers.Clear();
    }
}

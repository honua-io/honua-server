// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.ServiceDefaults;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerEditsHandler
{
    private static readonly TimeSpan PostCommitSideEffectTimeout = TimeSpan.FromSeconds(10);

    private readonly record struct ApplyEditsCompletion
    {
        public required HonuaTelemetryScope Scope { get; init; }
        public required string ServiceId { get; init; }
        public required int LayerId { get; init; }
        public required ApplyEditsResponse Response { get; init; }
        public required int FeatureCount { get; init; }
    }

    private readonly record struct PostCommitEventTarget
    {
        public required string ServiceId { get; init; }
        public required int LayerId { get; init; }
        public required int? LayerSrid { get; init; }
        public required string RequestId { get; init; }
    }

    private readonly record struct PostCommitDispatch
    {
        public required string ServiceId { get; init; }
        public required int LayerId { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required EditOperationContext Context { get; init; }
        public required bool CommittedRows { get; init; }
        public required bool MayHaveCommitted { get; init; }
        public AmbientFeatureEditTransaction? AmbientTransaction { get; init; }
    }

    private Task DispatchPostCommitAsync(in PostCommitDispatch dispatch)
    {
        if (dispatch.CommittedRows)
        {
            if (dispatch.AmbientTransaction is null)
            {
                return RunPostCommitSideEffectsAsync(dispatch.ServiceId, dispatch.LayerId, dispatch.Resource, dispatch.Context);
            }

            var targetServiceId = dispatch.ServiceId;
            var targetLayerId = dispatch.LayerId;
            var committedContext = dispatch.Context;
            var committedResource = dispatch.Resource;
            dispatch.AmbientTransaction.InvalidatedLayers.Add((targetServiceId, targetLayerId));
            dispatch.AmbientTransaction.AfterCommit.Add(_ =>
                RunPostCommitSideEffectsAsync(targetServiceId, targetLayerId, committedResource, committedContext));
            return Task.CompletedTask;
        }

        if (!dispatch.MayHaveCommitted)
        {
            return Task.CompletedTask;
        }

        if (dispatch.AmbientTransaction is null)
        {
            return InvalidateLayerAfterUnknownCommitAsync(dispatch.ServiceId, dispatch.LayerId);
        }

        dispatch.AmbientTransaction.InvalidatedLayers.Add((dispatch.ServiceId, dispatch.LayerId));
        return Task.CompletedTask;
    }

    private void RecordApplyEditsCompletion(in ApplyEditsCompletion completion)
    {
        if (completion.Response.Success)
        {
            completion.Scope.SetSuccess(completion.FeatureCount);
            FeatureServerLog.ApplyEditsCompleted(_logger, completion.ServiceId, completion.LayerId, true);
            return;
        }

        completion.Scope.SetError();
        var (failedRowCount, firstErrorCode) = SummarizeEditFailures(completion.Response);
        FeatureServerLog.ApplyEditsCompletedWithFailures(
            _logger, completion.ServiceId, completion.LayerId, failedRowCount, firstErrorCode);
    }

    private static (int FailedRowCount, int? FirstErrorCode) SummarizeEditFailures(ApplyEditsResponse response)
    {
        var failedCount = 0;
        int? firstErrorCode = null;
        foreach (var entry in EnumerateResults(response))
        {
            if (entry.Success)
            {
                continue;
            }

            failedCount++;
            firstErrorCode ??= entry.Error?.Code;
        }

        return (failedCount, firstErrorCode);
    }

    private static IEnumerable<EditResult> EnumerateResults(ApplyEditsResponse response)
        => (response.AddResults ?? [])
            .Concat(response.UpdateResults ?? [])
            .Concat(response.DeleteResults ?? []);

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

    private async Task PublishFeatureChangeEventsAsync(
        PostCommitEventTarget target,
        EditOperationContext context,
        CancellationToken cancellationToken)
    {
        await PublishCreateChangeEventsAsync(target, context, cancellationToken).ConfigureAwait(false);
        await PublishUpdateChangeEventsAsync(target, context, cancellationToken).ConfigureAwait(false);
        await PublishDeleteChangeEventsAsync(target, context, cancellationToken).ConfigureAwait(false);
    }

    private async Task PublishCreateChangeEventsAsync(
        PostCommitEventTarget target,
        EditOperationContext context,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < context.CreateFeatures.Count; i++)
        {
            var result = context.AddResults?[context.CreateIndexes[i]];
            if (result is not { Success: true, ObjectId: { } objectId })
            {
                continue;
            }

            var eventObjectId = context.CreateEventObjectIds.Count > i ? context.CreateEventObjectIds[i] ?? objectId : objectId;
            var geometryChanged = i < context.CreateGeometryChanged.Count && context.CreateGeometryChanged[i];
            await _mutationEventService.PublishAsync(
                _httpContextAccessor.HttpContext!,
                target.LayerId,
                eventObjectId,
                "create",
                HonuaTelemetry.Protocols.FeatureServer,
                cancellationToken,
                mutationFeature: context.CreateFeatures[i],
                serviceId: target.ServiceId,
                requestId: target.RequestId,
                geometryChanged: geometryChanged,
                layerSrid: target.LayerSrid).ConfigureAwait(false);
        }
    }

    private async Task PublishUpdateChangeEventsAsync(
        PostCommitEventTarget target,
        EditOperationContext context,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < context.UpdateFeatures.Count; i++)
        {
            var result = context.UpdateResults?[context.UpdateIndexes[i]];
            if (result is not { Success: true })
            {
                continue;
            }

            var geometryChanged = i < context.UpdateGeometryChanged.Count && context.UpdateGeometryChanged[i];
            await _mutationEventService.PublishAsync(
                _httpContextAccessor.HttpContext!,
                target.LayerId,
                context.UpdateFeatures[i].Id,
                "update",
                HonuaTelemetry.Protocols.FeatureServer,
                cancellationToken,
                mutationFeature: context.UpdateFeatures[i],
                serviceId: target.ServiceId,
                requestId: target.RequestId,
                geometryChanged: geometryChanged,
                layerSrid: target.LayerSrid).ConfigureAwait(false);
        }
    }

    private async Task PublishDeleteChangeEventsAsync(
        PostCommitEventTarget target,
        EditOperationContext context,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < context.DeleteIndexes.Count; i++)
        {
            var result = context.DeleteResults?[context.DeleteIndexes[i]];
            if (result is not { Success: true })
            {
                continue;
            }

            var deleteFeature = context.DeleteFeatures.Count > i ? context.DeleteFeatures[i] : null;
            await _mutationEventService.PublishAsync(
                _httpContextAccessor.HttpContext!,
                target.LayerId,
                context.DeleteIds[i],
                "delete",
                HonuaTelemetry.Protocols.FeatureServer,
                cancellationToken,
                mutationFeature: deleteFeature,
                serviceId: target.ServiceId,
                requestId: target.RequestId,
                geometryChanged: false,
                layerSrid: target.LayerSrid).ConfigureAwait(false);
        }
    }
}

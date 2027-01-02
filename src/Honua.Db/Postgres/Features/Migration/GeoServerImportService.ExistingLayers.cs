// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Security.Domain;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoServerImportService
{
    private const string DefaultServiceName = "default";

    private sealed record LayerPublishConflict
    {
        public required string RowsNote { get; init; }
        public required MigrationApplyPlanStep Step { get; init; }
        public required LayerPublishRequest PublishRequest { get; init; }
        public required int? ExistingLayerId { get; init; }

        // False for the layer's own copy, which no other source layer can have published.
        public required bool IsSourceTable { get; init; }
        public required IReadOnlyDictionary<string, int> PublishedLayerIdsBySourceId { get; init; }
    }

    private async Task<MigrationApplyExecutionStepResult> HandleLayerPublishingConflictAsync(
        LayerPublishConflict conflict,
        CancellationToken cancellationToken)
    {
        if (_layerPublishingService == null || conflict.ExistingLayerId is not { } existingLayerId)
        {
            return HoldForReview(
                conflict,
                "A catalog layer for the target table already exists, but the publisher did not return the existing layer id needed to link it to the target service.");
        }

        try
        {
            return await FindReasonToHoldAsync(conflict, existingLayerId, cancellationToken).ConfigureAwait(false) is { } reason
                ? HoldForReview(conflict, reason)
                : await LinkExistingLayerAsync(conflict, existingLayerId, cancellationToken).ConfigureAwait(false);
        }
        catch (LayerPublishingException refused) when (refused.ErrorKind == LayerPublishingErrorKind.Validation)
        {
            return HoldForReview(
                conflict,
                $"Catalog layer {existingLayerId} already exists, but it could not be linked to the target service: {refused.Message}");
        }
        catch (LayerPublishingException ex)
        {
            Log.ApplyStepFailed(_logger, $"conflict-recovery:{ex.ErrorKind}", conflict.Step.SourceId, ex);
            return CreateExecutionStepResult(
                conflict.Step,
                "failed",
                "The catalog apply conflict recovery failed in the target catalog publisher and requires operator review.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.ApplyStepFailed(_logger, "conflict-recovery", conflict.Step.SourceId, ex);
            return CreateExecutionStepResult(
                conflict.Step,
                "failed",
                "The catalog apply conflict recovery failed unexpectedly and requires operator review.");
        }
    }

    private static MigrationApplyExecutionStepResult HoldForReview(LayerPublishConflict conflict, string reason)
        => CreateExecutionStepResult(conflict.Step, "manual-review", reason);

    private async Task<MigrationApplyExecutionStepResult> LinkExistingLayerAsync(
        LayerPublishConflict conflict, int existingLayerId, CancellationToken cancellationToken)
    {
        var publishRequest = conflict.PublishRequest;
        var linkedLayer = await _layerPublishingService!.LinkExistingLayerToServiceAsync(
                _connectionProvider.GetConnectionString(),
                existingLayerId,
                publishRequest.ServiceName ?? DefaultServiceName,
                publishRequest.Enabled,
                cancellationToken)
            .ConfigureAwait(false);
        return linkedLayer is null
            ? HoldForReview(
                conflict,
                "A catalog layer for the target table already exists, but it could not be linked to the target service automatically.")
            : CreateExecutionStepResult(
                conflict.Step,
                "already-applied",
                $"Catalog layer {linkedLayer.StorageLayerId} already exists for target table {publishRequest.Schema}.{publishRequest.Table} and is linked to target service {linkedLayer.ServiceName}. {conflict.RowsNote}",
                linkedLayer.StorageLayerId);
    }

    private async Task<string?> FindReasonToHoldAsync(
        LayerPublishConflict conflict, int existingLayerId, CancellationToken cancellationToken)
    {
        var publishRequest = conflict.PublishRequest;
        if (await FindOtherLayerOnTableAsync(conflict, existingLayerId, cancellationToken).ConfigureAwait(false) is { } otherLayer)
        {
            return $"Table {publishRequest.Schema}.{publishRequest.Table} is already published as catalog layer {existingLayerId} for '{otherLayer}'. A table publishes one layer, so this layer was not created; publish it from its own table or view.";
        }

        var access = await _layerPublishingService!.FindLayerAccessAsync(
                _connectionProvider.GetConnectionString(),
                new PublishedLayerReference(existingLayerId, publishRequest.ServiceName ?? DefaultServiceName),
                cancellationToken)
            .ConfigureAwait(false);
        return DescribeAccessDifference(publishRequest, access) is { } difference
            ? $"Catalog layer {existingLayerId} already exists and was left unchanged: {difference} Change the layer yourself, or import with settings that match it."
            : null;
    }

    private static string? DescribeAccessDifference(LayerPublishRequest publishRequest, PublishedLayerAccess? access)
    {
        if (access is null)
        {
            return "its access policy and enabled state could not be read.";
        }

        if (access.IsPublishedOnlyByOtherServices)
        {
            return "it is already published by another service.";
        }

        if (!HasSameAccess(publishRequest.AccessPolicy, access.AccessPolicy))
        {
            return "its access policy differs from the access rules of the source.";
        }

        if (publishRequest.Enabled == access.Enabled)
        {
            return null;
        }

        return access.Enabled
            ? "it is enabled, but this import would disable it."
            : "it is disabled, but this import would enable it.";
    }

    private static bool HasSameAccess(AccessPolicy? requested, AccessPolicy? current)
        => requested is null || current is null
            ? requested is null && current is null
            : requested.AllowAnonymous == current.AllowAnonymous &&
              requested.AllowAnonymousWrite == current.AllowAnonymousWrite &&
              HasSameRoles(requested.AllowedRoles, current.AllowedRoles) &&
              HasSameRoles(requested.AllowedWriteRoles, current.AllowedWriteRoles);

    private static bool HasSameRoles(string[]? requested, string[]? current)
        => new HashSet<string>(requested ?? [], StringComparer.OrdinalIgnoreCase).SetEquals(current ?? []);

    // Names the different source layer that already publishes the table, from this run or an earlier
    // one; null when the published layer is this one.
    private async Task<string?> FindOtherLayerOnTableAsync(
        LayerPublishConflict conflict, int existingLayerId, CancellationToken cancellationToken)
    {
        if (!conflict.IsSourceTable)
        {
            return null;
        }

        if (conflict.PublishedLayerIdsBySourceId.FirstOrDefault(published => published.Value == existingLayerId).Key is { } sourceId)
        {
            return sourceId;
        }

        var existingName = await _layerPublishingService!.FindLayerNameAsync(
                _connectionProvider.GetConnectionString(), existingLayerId, cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(existingName, conflict.PublishRequest.LayerName, StringComparison.OrdinalIgnoreCase) ? null : existingName;
    }
}

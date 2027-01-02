// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.ExceptionServices;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin.Exports;

internal sealed record PublicExportEligibilitySweepResult(
    Exception? UnpublishCheckFailure = null,
    Exception? PolicyVerificationFailure = null,
    int UnverifiedExportCount = 0)
{
    public IReadOnlyList<PromotedExportRecord> UnconfirmedCanaries { get; init; } = [];
}

internal sealed partial class PublicExportRevocationService
{
    private const int MaxExportsNamedPerLog = 10;

    public async Task OnAdministrativeAccessChangeAsync(
        string? serviceId,
        IReadOnlyCollection<int>? layerIds,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var sweep = await SweepEligibilityAsync(cancellationToken).ConfigureAwait(false);
            if ((sweep.PolicyVerificationFailure ?? sweep.UnpublishCheckFailure) is { } failure)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }
        catch
        {
            RequestSweep();
            throw;
        }
    }

    internal void RequestSweep() => deps.SweepRequest.Request();

    internal bool TryTakeSweepRequest() => deps.SweepRequest.TryTake();

    private sealed class EligibilitySweepState(MetadataV2GraphSnapshot snapshot, string changeId)
    {
        public MetadataV2GraphSnapshot Snapshot { get; } = snapshot;
        public string ChangeId { get; } = changeId;
        public Exception? FirstUnpublishCheckFailure { get; set; }
        public List<(string PublicationId, PublicExportPolicyFailure Failure)> Unverified { get; } = [];
        public List<PromotedExportRecord> UnconfirmedCanaries { get; } = [];

        public PublicExportEligibilitySweepResult ToResult()
            => new(FirstUnpublishCheckFailure, Unverified.FirstOrDefault().Failure?.Exception, Unverified.Count)
            {
                UnconfirmedCanaries = UnconfirmedCanaries
            };
    }

    // Re-evaluates every promoted export. Policy-read and unpublish-check failures for one export
    // are logged and returned without revoking that export, while remaining exports are still checked.
    // Failures that stop the whole sweep (graph, promoted list) still throw.
    internal async Task<PublicExportEligibilitySweepResult> SweepEligibilityAsync(CancellationToken cancellationToken)
    {
        if (deps.Destination is null)
        {
            return new PublicExportEligibilitySweepResult();
        }

        var promoted = await deps.StateStore.ListPromotedAsync(cancellationToken).ConfigureAwait(false);
        if (promoted.Count == 0)
        {
            return new PublicExportEligibilitySweepResult();
        }

        var state = new EligibilitySweepState(
            await deps.GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false),
            ResolveCurrentChangeId());
        foreach (var export in promoted)
        {
            await SweepExportAsync(export, state, cancellationToken).ConfigureAwait(false);
        }

        if (state.Unverified.Count > 0)
        {
            LogUnverifiedExports(state.Unverified);
        }

        return state.ToResult();
    }

    private void LogUnverifiedExports(List<(string PublicationId, PublicExportPolicyFailure Failure)> unverified)
        => LogPolicyVerificationFailed(
            logger,
            unverified.Count,
            string.Join(", ", unverified.Take(MaxExportsNamedPerLog)
                .Select(export => $"{export.PublicationId} (layer {export.Failure.LayerId})")),
            unverified[0].Failure.Exception);

    private async Task SweepExportAsync(
        PromotedExportRecord export,
        EligibilitySweepState state,
        CancellationToken cancellationToken)
    {
        var eligibility = await EvaluateEligibilityAsync(export, state.Snapshot, cancellationToken).ConfigureAwait(false);
        if (eligibility is { IsUnverified: true, PolicyFailure: { } unverified })
        {
            state.Unverified.Add((export.PublicationId, unverified));
            return;
        }

        if (!eligibility.IsEligible)
        {
            LogExportIneligible(logger, export.PublicationId, eligibility.Reason, eligibility.PolicyFailure?.Exception);
            await RequestRevocationAsync(
                new PublicExportRevocationRequest(export.PublicationId, ReasonAccessRestricted, state.ChangeId),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var failure = await TryRevokeIfUnpublishedAsync(
            export, state.ChangeId, cancellationToken).ConfigureAwait(false);
        state.FirstUnpublishCheckFailure ??= failure;
        if (!export.IsPendingCopy && export.CanaryState != PublicExportCanaryState.Readable)
        {
            state.UnconfirmedCanaries.Add(export);
        }
    }

    private async Task<Exception?> TryRevokeIfUnpublishedAsync(
        PromotedExportRecord export,
        string changeId,
        CancellationToken cancellationToken)
    {
        bool unpublished;
        try
        {
            unpublished = await IsUnpublishedAsync(export, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogUnpublishCheckFailed(logger, export.PublicationId, ex);
            return ex;
        }

        if (unpublished)
        {
            await RequestRevocationAsync(
                new PublicExportRevocationRequest(export.PublicationId, ReasonUnpublished, changeId),
                cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<bool> IsUnpublishedAsync(
        PromotedExportRecord export,
        CancellationToken cancellationToken)
    {
        if (deps.PrivateStorage is null || deps.PrivateStorageOptions is null)
        {
            return false;
        }

        var store = ExportStore.Create(deps.PrivateStorage, deps.PrivateStorageOptions.Value, export.PublicationId);
        var pointer = await store.ReadPointerAsync(cancellationToken).ConfigureAwait(false);
        if (pointer is null)
        {
            return true;
        }

        var marker = await store.ReadUnpublishedAsync(cancellationToken).ConfigureAwait(false);
        return marker is not null && pointer.SwitchedAt <= marker.UnpublishedAt;
    }

    private Task<PublicExportEligibilityResult> EvaluateEligibilityAsync(
        PromotedExportRecord export,
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken)
        => deps.Eligibility.EvaluateSnapshotAsync(
            snapshot,
            new PublicExportLayerTarget(export.ServiceId, export.ResourceId, export.LayerId),
            cancellationToken);

    [LoggerMessage(EventId = 10341, Level = LogLevel.Warning,
        Message = "Failed to check unpublish state for promoted export {PublicationId}; deferring to next sweep.")]
    private static partial void LogUnpublishCheckFailed(
        ILogger logger, string publicationId, Exception exception);

    [LoggerMessage(EventId = 10346, Level = LogLevel.Warning,
        Message = "Read policies could not be verified for {UnverifiedCount} promoted export(s), including {Exports}; they stay public until the next sweep verifies them.")]
    private static partial void LogPolicyVerificationFailed(
        ILogger logger, int unverifiedCount, string exports, Exception exception);

    [LoggerMessage(EventId = 10349, Level = LogLevel.Warning,
        Message = "Promoted export {PublicationId} {Reason}; withdrawing its public copy.")]
    private static partial void LogExportIneligible(
        ILogger logger, string publicationId, string? reason, Exception? exception);
}

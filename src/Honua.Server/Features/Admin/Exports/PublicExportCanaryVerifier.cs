// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.Exports;

// Records whether an anonymous reader can fetch a promoted Export through its public URL.
internal sealed class PublicExportCanaryVerifier(PublicExportPromoterDependencies deps)
{
    internal const int MaxRechecksPerPass = 10;
    internal static readonly TimeSpan RecheckPassTimeout = TimeSpan.FromSeconds(30);

    // Shuffled so that URLs that stay unreadable cannot keep the others from being checked.
    public async Task RecheckAsync(IReadOnlyList<PromotedExportRecord> unconfirmed, CancellationToken cancellationToken)
    {
        using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        pass.CancelAfter(RecheckPassTimeout);
        await Task.WhenAll(unconfirmed.Shuffle().Take(MaxRechecksPerPass).Select(record => VerifyAsync(record, pass.Token)))
            .ConfigureAwait(false);
    }

    // Returns null when the export was revoked or superseded during the check.
    public async Task<PromotedExportRecord?> VerifyAsync(PromotedExportRecord record, CancellationToken cancellationToken)
    {
        var publicUrl = new Uri(record.CollectionUrl);
        var result = await deps.Canary.CheckAsync(publicUrl, cancellationToken).ConfigureAwait(false);
        var verified = record with
        {
            CanaryState = result.IsReadable ? PublicExportCanaryState.Readable : PublicExportCanaryState.Unreadable,
            CanaryDetail = result.Detail
        };
        if (verified == record)
        {
            return record;
        }

        if (!await TrySaveAsync(verified, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (!result.IsReadable && record.CanaryState != PublicExportCanaryState.Unreadable)
        {
            await NotifyUnreadableAsync(verified, cancellationToken).ConfigureAwait(false);
        }

        return verified;
    }

    private async Task<bool> TrySaveAsync(PromotedExportRecord verified, CancellationToken cancellationToken)
    {
        using var turn = await PublicExportPublicationTurn.EnterAsync(verified.PublicationId, cancellationToken).ConfigureAwait(false);
        var current = await deps.StateStore.GetPromotedAsync(verified.PublicationId, cancellationToken).ConfigureAwait(false);
        if (current is null
            || current.IsPendingCopy
            || current.Version != verified.Version
            || await deps.Revocation.HasPendingAsync(verified.PublicationId, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        await deps.StateStore.SavePromotedAsync(
            current with { CanaryState = verified.CanaryState, CanaryDetail = verified.CanaryDetail },
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    private Task NotifyUnreadableAsync(PromotedExportRecord record, CancellationToken cancellationToken)
        => deps.OpsNotifier.NotifyCanaryFailedAsync(
            new PublicExportCanaryFailure
            {
                PublicationId = record.PublicationId,
                Version = record.Version,
                PublicUrl = new Uri(record.CollectionUrl),
                Detail = FailureDetail(record)
            },
            cancellationToken);

    internal static string FailureDetail(PromotedExportRecord record)
        => record.CanaryDetail ?? "Public canary request failed.";
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcApiFeaturesImportService
{
    private sealed record ScopeCheckContext(
        OgcApiFeaturesImportRequest Request,
        Uri ServiceUri,
        OgcApiFeaturesSinkTarget Target,
        (string? Filter, string? Bbox, string? Datetime) Filters,
        TimeSpan Elapsed,
        List<string> Warnings);

    private async Task<(bool ScopeDriftDetected, string? ManualReviewReason, OgcApiFeaturesImportResult? ConflictResult)> CheckAndRecordScopeAsync(
        ScopeCheckContext context,
        CancellationToken cancellationToken)
    {
        var sourceKey = OgcApiFeaturesSourceScope.ComputeSourceKey(context.ServiceUri, context.Request.CollectionId);
        var filterScope = ComputeScopeSignature(context.Filters.Filter, context.Filters.Bbox, context.Filters.Datetime);
        var scopeSignature = OgcApiFeaturesSourceScope.Encode(sourceKey, filterScope);
        var targetName = $"{context.Target.Schema}.{context.Target.Table}";
        var scopeDriftDetected = false;
        string? manualReviewReason = null;
        try
        {
            var priorScope = await _sink.GetLastScopeSignatureAsync(context.Target, cancellationToken).ConfigureAwait(false);
            if (OgcApiFeaturesSourceScope.TryParse(priorScope, out var priorSourceKey, out var priorFilterScope)
                && !string.Equals(priorSourceKey, sourceKey, StringComparison.Ordinal))
            {
                return (false, null, Failure(
                    context.Request,
                    OgcApiFeaturesTargetSourceConflictException.CreateSafeMessage(targetName),
                    OgcApiFeaturesImportErrorCodes.TargetSourceConflict,
                    context.Elapsed,
                    target: targetName,
                    warnings: context.Warnings));
            }

            if (!string.IsNullOrEmpty(priorFilterScope) &&
                !string.Equals(priorFilterScope, filterScope, StringComparison.Ordinal))
            {
                scopeDriftDetected = true;
                manualReviewReason =
                    "OGC API Features import scope changed since the previous run; previously-imported rows that fall outside the new filter/bbox/datetime were NOT deleted and require manual reconciliation.";
                context.Warnings.Add(manualReviewReason);
                Log.ScopeDriftDetected(_logger, context.Request.CollectionId, targetName, priorFilterScope, filterScope);
            }

            await _sink.RecordScopeSignatureAsync(context.Target, scopeSignature, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            // Sink implementation explicitly opted out of scope tracking; treat as a first run.
        }

        return (scopeDriftDetected, manualReviewReason, null);
    }
}

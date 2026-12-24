// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public sealed partial class OgcApiFeaturesImportService
{
    private sealed record ScopeCheckContext
    {
        public required OgcApiFeaturesImportRequest Request { get; init; }

        public required Uri ServiceUri { get; init; }

        public required OgcApiFeaturesSinkTarget Target { get; init; }

        public required (string? Filter, string? Bbox, string? Datetime) Filters { get; init; }

        public required TimeSpan Elapsed { get; init; }

        public required List<string> Warnings { get; init; }
    }

    private sealed record ScopeCheck(string SourceKey, string Signature)
    {
        public string? DriftReason { get; init; }

        public OgcApiFeaturesImportResult? ConflictResult { get; init; }
    }

    private async Task<ScopeCheck> CheckScopeAsync(ScopeCheckContext context, CancellationToken cancellationToken)
    {
        var sourceKey = OgcApiFeaturesSourceScope.ComputeSourceKey(context.ServiceUri, context.Request.CollectionId);
        var filterScope = ComputeScopeSignature(context.Filters.Filter, context.Filters.Bbox, context.Filters.Datetime);
        var check = new ScopeCheck(sourceKey, OgcApiFeaturesSourceScope.Encode(sourceKey, filterScope));
        var targetName = $"{context.Target.Schema}.{context.Target.Table}";
        var prior = await ReadPriorScopeAsync(context.Target, cancellationToken).ConfigureAwait(false);
        if (prior.SourceKey is not null && !string.Equals(prior.SourceKey, sourceKey, StringComparison.Ordinal))
        {
            if (!context.Request.AcceptMovedSource)
            {
                return check with
                {
                    ConflictResult = Failure(
                        context.Request,
                        OgcApiFeaturesTargetSourceConflictException.CreateSafeMessage(targetName),
                        OgcApiFeaturesImportErrorCodes.TargetSourceConflict,
                        context.Elapsed,
                        target: targetName,
                        warnings: context.Warnings)
                };
            }

            context.Warnings.Add(
                $"Target table '{targetName}' holds features imported from another address; acceptMovedSource lets this import continue it when the collection is the same.");
        }

        return check with { DriftReason = RecordScopeDrift(context, (targetName, prior.FilterScope, filterScope)) };
    }

    private async Task<OgcApiFeaturesSourceScope.ParsedScope> ReadPriorScopeAsync(
        OgcApiFeaturesSinkTarget target, CancellationToken cancellationToken)
    {
        try
        {
            return OgcApiFeaturesSourceScope.Parse(await _sink.GetLastScopeSignatureAsync(target, cancellationToken).ConfigureAwait(false));
        }
        catch (NotSupportedException)
        {
            // The sink does not track scopes, so every run is a first run.
            return OgcApiFeaturesSourceScope.Parse(null);
        }
    }

    // Recorded only once there are rows to store: an import that stores nothing must not reserve the table for its source.
    private async Task RecordScopeAsync(OgcApiFeaturesSinkTarget target, string signature, CancellationToken cancellationToken)
    {
        try
        {
            await _sink.RecordScopeSignatureAsync(target, signature, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            // The sink does not track scopes.
        }
    }

    private string? RecordScopeDrift(
        ScopeCheckContext context,
        (string TargetName, string PriorFilter, string CurrentFilter) scope)
    {
        if (string.IsNullOrEmpty(scope.PriorFilter)
            || string.Equals(scope.PriorFilter, scope.CurrentFilter, StringComparison.Ordinal))
        {
            return null;
        }

        const string reason =
            "OGC API Features import scope changed since the previous run; previously-imported rows that fall outside the new filter/bbox/datetime were NOT deleted and require manual reconciliation.";
        context.Warnings.Add(reason);
        Log.ScopeDriftDetected(_logger, context.Request.CollectionId, scope.TargetName, scope.PriorFilter, scope.CurrentFilter);
        return reason;
    }
}

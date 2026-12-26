// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    private readonly ICatalogActivationWatchStore? _catalogActivationWatches;
    internal const string RuleCatalogActivationRolledBack = "catalog-activation-rolled-back";
    internal const string RuleCatalogActivationUnjudged = "catalog-activation-watch-unjudged";
    internal const string CatalogRollbackSourceId = EvidencePostureVocabulary.SourceIds.FindingsCatalogRollbacks;
    private const string CatalogRollbackBackendId = "catalog-activation-watch-store";

    private async Task<EvidenceSourceEnvelope> EvaluateCatalogRollbacksAsync(List<OpsFinding> findings, CancellationToken cancellationToken)
    {
        if (_catalogActivationWatches is null)
        {
            return EvidencePostureFactory.NotConfigured(CatalogRollbackSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore, CatalogRollbackBackendId);
        }

        IReadOnlyList<CatalogActivationWatch> watches;
        IReadOnlyList<CatalogActivationWatch> unjudged;
        try
        {
            watches = await _catalogActivationWatches.ReadRecentRollbacksAsync(cancellationToken).ConfigureAwait(false);
            unjudged = await _catalogActivationWatches.ReadRecentUnjudgedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return EvidencePostureFactory.Unavailable(CatalogRollbackSourceId,
                EvidencePostureVocabulary.BackendKinds.DurableStore, CatalogRollbackBackendId,
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable, maximumAge: SignalValidity);
        }

        AddCatalogRollbackFindings(findings, watches);
        AddCatalogUnjudgedFindings(findings, unjudged);
        if (watches.Count >= ICatalogActivationWatchStore.ReadLimit || unjudged.Count >= ICatalogActivationWatchStore.ReadLimit)
        {
            return BuildTruncatedStoreSource(CatalogRollbackSourceId, CatalogRollbackBackendId, _clock.GetUtcNow());
        }

        return EvidencePostureFactory.Complete(CatalogRollbackSourceId,
            EvidencePostureVocabulary.BackendKinds.DurableStore, CatalogRollbackBackendId,
            _clock.GetUtcNow(), SignalValidity);
    }

    private static void AddCatalogRollbackFindings(List<OpsFinding> findings, IReadOnlyList<CatalogActivationWatch> watches)
    {
        foreach (var watch in watches)
        {
            const string rule = RuleCatalogActivationRolledBack;
            var subject = new OpsFindingSubject { OperationId = watch.ChangeId };
            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(rule, subject),
                Rule = rule,
                Severity = OpsFindingSeverity.Warning,
                Title = "Honua undid a catalog change after serving health regressed",
                Explanation = $"Catalog revision {watch.Revision} was undone by revision {watch.RollbackRevision}. {watch.Reason}",
                DetectedAt = watch.ActivatedAt,
                Subject = subject,
                EvidenceRefs = [$"catalog-activation:{watch.Id}"],
            });
        }
    }

    private static void AddCatalogUnjudgedFindings(List<OpsFinding> findings, IReadOnlyList<CatalogActivationWatch> watches)
    {
        foreach (var watch in watches)
        {
            var subject = new OpsFindingSubject { OperationId = $"catalog-watch-{watch.Id}" };
            findings.Add(new OpsFinding
            {
                Id = OpsFindingId.Create(RuleCatalogActivationUnjudged, subject),
                Rule = RuleCatalogActivationUnjudged,
                Severity = OpsFindingSeverity.Info,
                Title = $"Not enough requests to judge catalog revision {watch.Revision}",
                Explanation = watch.Reason ?? $"Catalog revision {watch.Revision} watch ended without enough requests to compare.",
                DetectedAt = watch.ActivatedAt,
                Subject = subject,
                EvidenceRefs = [$"catalog-activation:{watch.Id}", $"catalog-revision:{watch.Revision}"],
            });
        }
    }
}

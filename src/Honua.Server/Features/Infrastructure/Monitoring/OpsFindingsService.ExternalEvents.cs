// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal sealed partial class OpsFindingsService
{
    private const string ExternalEventsComponentId = "recent-events";
    private const string UnchangedConditionsComponentId = "unchanged-conditions";

    // Bounds one pass by the events that yield a finding, so events that yield none never displace them.
    internal const int ExternalEventFindingLimit = 10_000;

    internal static readonly TimeSpan ExternalEventWindow = TimeSpan.FromDays(14);

    private async Task<EvidenceSourceEnvelope?> EvaluateExternalEventsAsync(
        DateTimeOffset now, List<OpsFinding> findings, CancellationToken cancellationToken)
    {
        if (_externalEventStore is null)
        {
            return null;
        }

        var collection = new OpsFindingsStoreCollection(
            EvidencePostureVocabulary.SourceIds.FindingsExternalEvents,
            EvidencePostureVocabulary.BackendKinds.DurableStore,
            "postgres-ops-external-events", _clock);
        var mapped = await ReadExternalEventFindingsAsync(collection, now, cancellationToken).ConfigureAwait(false);
        var unchangedConditions = await collection.ReadAsync(UnchangedConditionsComponentId,
            token => _externalEventStore.ReadUnchangedConditionsAsync(now - ExternalEventWindow, token), cancellationToken).ConfigureAwait(false);
        mapped.AddRange(OpsExternalEventMapper.MapEach(unchangedConditions.Value ?? [], now));
        findings.AddRange(OpsExternalEventMapper.Consolidate(mapped, now));

        return collection.Publish(_collectionLedger, SignalValidity);
    }

    private async Task<List<OpsPlatformReport>> ReadExternalEventFindingsAsync(
        OpsFindingsStoreCollection collection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var mapped = new List<OpsPlatformReport>();
        var query = new OpsExternalEventQuery { Since = now - ExternalEventWindow, Kinds = OpsExternalEventMapper.FindingKinds };
        for (var page = 1; ; page++)
        {
            var read = await collection.ReadAsync(
                page == 1 ? ExternalEventsComponentId : $"{ExternalEventsComponentId}:page-{page}",
                token => _externalEventStore!.ReadRecentAsync(query, token), cancellationToken).ConfigureAwait(false);
            if (!read.Succeeded || read.Value is not { } events)
            {
                return mapped;
            }

            mapped.AddRange(OpsExternalEventMapper.MapEach(events, now));
            if (events.Count < query.PageSize)
            {
                return mapped;
            }

            if (mapped.Count >= ExternalEventFindingLimit)
            {
                collection.ExpectUncollected($"{ExternalEventsComponentId}:beyond-finding-limit");
                return mapped;
            }

            query = query with { After = events[^1] };
        }
    }
}

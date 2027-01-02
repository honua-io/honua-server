// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// The operations inbox shows one finding for all events of one incident. This finds that finding for each event.
internal sealed class OpsShownFindings
{
    private readonly Dictionary<string, OpsFinding> _byEvidence;

    private OpsShownFindings(IEnumerable<OpsFinding> findings)
        => _byEvidence = findings
            .SelectMany(static finding => finding.EvidenceRefs, static (finding, evidence) => (finding, evidence))
            .GroupBy(static entry => entry.evidence, StringComparer.Ordinal)
            .ToDictionary(static entries => entries.Key, static entries => entries.First().finding, StringComparer.Ordinal);

    internal OpsFinding? For(OpsExternalEvent externalEvent)
        => _byEvidence.GetValueOrDefault(OpsExternalEventMapper.EvidenceOf(externalEvent));

    internal static async Task<OpsShownFindings> ReadAsync(
        IOpsExternalEventStore store, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - OpsFindingsService.ExternalEventWindow;
        var unchanged = await store.ReadUnchangedConditionsAsync(since, cancellationToken).ConfigureAwait(false);
        var reports = OpsExternalEventMapper.MapEach(unchanged, now).ToList();
        var query = new OpsExternalEventQuery { Since = since, Kinds = OpsExternalEventMapper.FindingKinds };
        IReadOnlyList<OpsExternalEvent> events;
        do
        {
            events = await store.ReadRecentAsync(query, cancellationToken).ConfigureAwait(false);
            reports.AddRange(OpsExternalEventMapper.MapEach(events, now));
            query = query with { After = events.Count > 0 ? events[^1] : null };
        }
        while (events.Count >= query.PageSize && reports.Count < OpsFindingsService.ExternalEventFindingLimit);

        return new OpsShownFindings(OpsExternalEventMapper.Consolidate(reports, now));
    }
}

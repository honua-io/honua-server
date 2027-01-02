// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// The operations inbox shows one finding for all events of one incident. This finds that finding for each event.
internal sealed class OpsShownFindings
{
    internal static readonly OpsShownFindings None = new([]);

    private readonly Dictionary<string, OpsFinding> _byEvidence;
    private readonly Dictionary<string, OpsFinding> _byId;

    private OpsShownFindings(IReadOnlyList<OpsFinding> findings)
    {
        _byEvidence = findings
            .SelectMany(static finding => finding.EvidenceRefs, static (finding, evidence) => (finding, evidence))
            .DistinctBy(static entry => entry.evidence, StringComparer.Ordinal)
            .ToDictionary(static entry => entry.evidence, static entry => entry.finding, StringComparer.Ordinal);
        _byId = findings.DistinctBy(static finding => finding.Id, StringComparer.Ordinal)
            .ToDictionary(static finding => finding.Id, StringComparer.Ordinal);
    }

    internal OpsFinding? For(OpsExternalEvent externalEvent, OpsFinding? reported)
        => _byEvidence.GetValueOrDefault(OpsExternalEventMapper.EvidenceOf(externalEvent))
            ?? (reported is not null && FollowsOneIncident(reported) ? _byId.GetValueOrDefault(reported.Id) : null);

    // Such a finding lists only its latest report as evidence, and all reports of the incident share its id.
    private static bool FollowsOneIncident(OpsFinding finding)
        => finding.Rule == OpsWatchdogEventMapper.Rule
            || finding.Rule.StartsWith(OpsExternalEventMapper.HealthFamily, StringComparison.Ordinal);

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

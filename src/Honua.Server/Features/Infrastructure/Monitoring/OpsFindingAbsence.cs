// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Decides whether a finding missing from an evaluation is really gone, or only went unseen because its source was not read.
internal static class OpsFindingAbsence
{
    private static readonly FrozenSet<string> SourcesWithKnownRules = OpsFindingEvidenceMap.SourcesOwnedByRules
        .Concat(OpsSelfChecks.SourceIdByRule.Values)
        .ToFrozenSet(StringComparer.Ordinal);

    public static bool IsConfirmed(string findingId, OpsFindingsEvaluation evaluation, DateTimeOffset now)
    {
        if (evaluation.UncheckedFindingIds.Contains(findingId))
        {
            return false;
        }

        var observers = ObserversOf(OpsFindingId.RuleOf(findingId), evaluation.IndividualSources);
        return observers.All(source => WasRead(source, now));
    }

    private static IEnumerable<EvidenceSourceEnvelope> ObserversOf(
        string? rule, IEnumerable<EvidenceSourceEnvelope> sources)
    {
        if (rule is null)
        {
            return sources;
        }

        if (OpsSelfChecks.SourceIdByRule.TryGetValue(rule, out var selfCheckSourceId))
        {
            return sources.Where(source => source.SourceId == selfCheckSourceId);
        }

        if (!OpsFindingEvidenceMap.Recognizes(rule))
        {
            return sources.Where(source => !SourcesWithKnownRules.Contains(source.SourceId));
        }

        var requiredSourceIds = OpsFindingEvidenceMap.RequiredSourceIds(rule);
        return sources.Where(source => requiredSourceIds.Contains(source.SourceId, StringComparer.Ordinal)
            || (rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence
                && source.SourceId == ManagedComposeObserver.SourceId));
    }

    // A partial layer scan names the layers it could not read, so its other layers count as read.
    private static bool WasRead(EvidenceSourceEnvelope source, DateTimeOffset now)
        => source.Completeness == EvidencePostureVocabulary.Completeness.NotConfigured
            || EvidencePostureFactory.IsActionable(EvidencePostureFactory.Validate(source, now))
            || (source.SourceId == OpsFindingsService.LayerSourceDriftSourceId
                && source.Completeness == EvidencePostureVocabulary.Completeness.Partial);
}

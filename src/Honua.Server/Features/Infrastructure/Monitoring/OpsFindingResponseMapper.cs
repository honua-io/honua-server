// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

internal static class OpsFindingResponseMapper
{
    public static OpsFindingView Map(OpsFinding finding) => Map(finding, posture: null);

    public static OpsFindingView Map(OpsFinding finding, EvidencePosture? posture) => Map(finding, posture, episode: null);

    // An open reminder episode carries when the problem was first seen and whether an administrator acknowledged it.
    public static OpsFindingView Map(OpsFinding finding, EvidencePosture? posture, OpsFindingEpisode? episode)
    {
        ArgumentNullException.ThrowIfNull(finding);

        var requiredSourceIds = OpsFindingEvidenceMap.RequiredSourceIds(finding);
        return new OpsFindingView
        {
            RequiredSourceIds = requiredSourceIds,
            ObservationWindow = BuildObservationWindow(requiredSourceIds, posture),
            Id = finding.Id,
            Rule = finding.Rule,
            Severity = finding.Severity.ToString(),
            Title = finding.Title,
            Explanation = finding.Explanation,
            DetectedAt = episode is not null && episode.FirstSeenAt < finding.DetectedAt ? episode.FirstSeenAt : finding.DetectedAt,
            AcknowledgedAt = episode?.AcknowledgedAt,
            AcknowledgedBy = episode?.AcknowledgedBy,
            Subject = new OpsFindingSubjectView
            {
                TargetId = finding.Subject.TargetId,
                WorkloadId = finding.Subject.WorkloadId,
                Channel = finding.Subject.Channel,
                OperationId = finding.Subject.OperationId,
                ReleaseVersion = finding.Subject.ReleaseVersion,
                Protocol = finding.Subject.Protocol,
            },
            EvidenceRefs = finding.EvidenceRefs,
            RecommendedAction = finding.RecommendedAction is null
                ? null
                : new OpsFindingActionView
                {
                    Kind = finding.RecommendedAction.Kind.ToString(),
                    Summary = finding.RecommendedAction.Summary,
                    Reason = finding.RecommendedAction.Reason,
                    AutoSafe = finding.RecommendedAction.AutoSafe,
                    BlastRadius = Math.Max(1, finding.RecommendedAction.BlastRadius),
                },
        };
    }

    // The window is built only from measured timestamps, and it stays empty when a required source has no observation time.
    private static EvidenceSourceCoverage? BuildObservationWindow(
        IReadOnlyList<string> requiredSourceIds,
        EvidencePosture? posture)
    {
        if (posture is null)
        {
            return null;
        }

        var required = posture.Sources
            .Where(source => requiredSourceIds.Contains(source.SourceId, StringComparer.Ordinal))
            .ToArray();
        if (required.Length != requiredSourceIds.Count)
        {
            return null;
        }

        var observations = required.Select(source => source.ObservedAt).OfType<DateTimeOffset>().ToArray();
        if (observations.Length != required.Length)
        {
            return null;
        }

        // Requested bounds are only published when every required source declared one.
        var requestedFrom = required.Select(source => source.Coverage?.RequestedFrom).OfType<DateTimeOffset>().ToArray();
        var requestedTo = required.Select(source => source.Coverage?.RequestedTo).OfType<DateTimeOffset>().ToArray();

        return new EvidenceSourceCoverage
        {
            RequestedFrom = requestedFrom.Length == required.Length ? requestedFrom.Min() : null,
            RequestedTo = requestedTo.Length == required.Length ? requestedTo.Max() : null,
            ReturnedFrom = observations.Min(),
            ReturnedTo = observations.Max(),
        };
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;

namespace Honua.Infrastructure.Monitoring;

// The one open-findings list the Console and agents read: each finding is dated from when its open episode was first seen.
internal static class OpsFindingsList
{
    public static async Task<OpsFindingsListResponse> ListOpenAsync(
        this IOpsFindingsEvidenceSource source,
        IOpsFindingEpisodeReader? episodes,
        CancellationToken cancellationToken)
    {
        var evaluation = await source.EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false);
        var openEpisodes = episodes is null
            ? new Dictionary<string, OpsFindingEpisode>()
            : await episodes.ReadOpenFindingEpisodesAsync(
                evaluation.Findings.Select(finding => finding.Id).ToArray(), cancellationToken).ConfigureAwait(false);
        return new OpsFindingsListResponse
        {
            // generatedAt remains response/evaluation time; source observation times live in the posture.
            GeneratedAt = evaluation.EvaluatedAt,
            EvidencePosture = evaluation.Posture,
            Findings = evaluation.Findings
                .Select(finding => OpsFindingResponseMapper.Map(finding, evaluation.Posture,
                    openEpisodes.GetValueOrDefault(finding.Id)))
                .ToArray(),
        };
    }
}

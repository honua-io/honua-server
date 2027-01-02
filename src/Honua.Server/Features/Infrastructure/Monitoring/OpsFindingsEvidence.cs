// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;

namespace Honua.Infrastructure.Monitoring;

// Both halves come from the same pass, so findings cannot be paired with a posture from a different instant.
internal sealed record OpsFindingsEvaluation
{
    public required DateTimeOffset EvaluatedAt { get; init; }

    public required IReadOnlyList<OpsFinding> Findings { get; init; }

    public required EvidencePosture Posture { get; init; }

    // Findings whose own subject was not read in this pass, although the rest of a partial source was.
    public IReadOnlySet<string> UncheckedFindingIds { get; init; } = new HashSet<string>();

    // Every source on its own, without the aggregate that summarises them.
    public IEnumerable<EvidenceSourceEnvelope> IndividualSources
        => Posture.Sources.Where(source => source.SourceId != EvidencePostureVocabulary.SourceIds.Findings);
}

internal interface IOpsFindingsEvidenceSource : IOpsFindingsService
{
    Task<OpsFindingsEvaluation> EvaluateWithEvidenceAsync(CancellationToken cancellationToken = default);
}

// A rule's required sources must be complete and fresh before its action may be routed.
internal static class OpsFindingEvidenceMap
{
    private static readonly IReadOnlyList<string> AlertDispatchSources =
        [EvidencePostureVocabulary.SourceIds.FindingsAlertDispatch];

    private static readonly IReadOnlyList<string> ControlPlaneSources =
        [EvidencePostureVocabulary.SourceIds.FindingsControlPlane];

    private static readonly IReadOnlyList<string> DeployPreflightSources =
        [EvidencePostureVocabulary.SourceIds.FindingsDeployPreflight];

    private static readonly IReadOnlyList<string> GpQueueSources =
        [EvidencePostureVocabulary.SourceIds.FindingsGpQueue];

    private static readonly IReadOnlyList<string> FailedJobSources =
        [EvidencePostureVocabulary.SourceIds.FindingsFailedJobs];

    private static readonly IReadOnlyList<string> WorkflowSources =
        [EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations];

    private static readonly IReadOnlyList<string> ServingLatencySources =
        [EvidencePostureVocabulary.SourceIds.FindingsServingLatencyRollup];

    private static readonly IReadOnlyList<string> DatabasePressureSources =
        [EvidencePostureVocabulary.SourceIds.FindingsDatabasePressure];

    private static readonly IReadOnlyList<string> BatchBackendSources =
        [EvidencePostureVocabulary.SourceIds.FindingsBatchBackends];

    private static readonly IReadOnlyList<string> CatalogRollbackSources =
        [EvidencePostureVocabulary.SourceIds.FindingsCatalogRollbacks];

    private static readonly IReadOnlyList<string> CacheObservabilitySources =
        [EvidencePostureVocabulary.SourceIds.FindingsCacheObservability];

    private static readonly IReadOnlyList<string> LayerSourceDriftSources =
        [EvidencePostureVocabulary.SourceIds.FindingsLayerSourceDrift];

    private static readonly IReadOnlyList<string> ReleaseDivergenceSources =
    [
        EvidencePostureVocabulary.SourceIds.FindingsControlPlane,
        EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations,
    ];

    private static readonly FrozenDictionary<string, IReadOnlyList<string>> SourcesByRule =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            [OpsFindingsService.RuleManagedComposeService] = [ManagedComposeObserver.SourceId],
            [OpsFindingsService.RuleAlertDispatchBacklog] = AlertDispatchSources,
            [OpsFindingsService.RuleAlertDispatchChannelFailure] = AlertDispatchSources,
            [OpsFindingsService.RulePlatformReleaseSkew] = ControlPlaneSources,
            [OpsFindingsService.RulePendingContractMigrations] = DeployPreflightSources,
            [OpsFindingsService.RuleGpQueueDepth] = GpQueueSources,
            [OpsFindingsService.RuleQueuedJobStalled] = GpQueueSources,
            [OpsFindingsService.RuleBackgroundJobFailed] = FailedJobSources,
            [OpsFindingsService.RuleDeployManualIntervention] = WorkflowSources,
            [OpsFindingsService.RuleLocalBackendSubstrate] = BatchBackendSources,
            [OpsFindingsService.RuleDbBoundedAdmissionPressure] = DatabasePressureSources,
            [OpsFindingsService.RuleAnonymousPressureAdmission] = [EvidencePostureVocabulary.SourceIds.FindingsAdmissionPressure],
            [OpsFindingsService.RuleServingLatencySlo] = ServingLatencySources,
            [OpsFindingsService.RulePlatformReleaseRuntimeDivergence] = ReleaseDivergenceSources,
            [OpsFindingsService.RuleCatalogActivationRolledBack] = CatalogRollbackSources,
            [OpsFindingsService.RuleCatalogActivationUnjudged] = CatalogRollbackSources,
            [OpsFindingsService.RuleServingResourceErrors] = ServingLatencySources,
            [OpsFindingsService.RuleCacheHitRatioLow] = CacheObservabilitySources,
            [OpsFindingsService.RuleCacheInvalidationLag] = CacheObservabilitySources,
            [OpsFindingsService.RuleCachePurgeStorm] = CacheObservabilitySources,
            [OpsFindingsService.RuleCachePurgeFailed] = CacheObservabilitySources,
            [OpsFindingsService.RuleCacheVariantExplosion] = CacheObservabilitySources,
            [OpsFindingsService.RuleCacheSecurityViolation] = CacheObservabilitySources,
            [OpsFindingsService.RuleCdnPurgeBudget] = CacheObservabilitySources,
            [OpsFindingsService.RuleLayerSourceDrift] = LayerSourceDriftSources,
            [OpsFindingsService.RuleLayerUnreadable] = LayerSourceDriftSources,
            [OpsFindingsService.RuleLayerEmptied] = LayerSourceDriftSources,
            [OpsNotificationCheckHealth.RuleFailed] = [OpsNotificationCheckHealth.SourceId],
            [OpsSelfChecks.CollectionRule] = [.. OpsSelfChecks.SourceIdByRule.Values],
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static IEnumerable<string> SourcesOwnedByRules => SourcesByRule.Values.SelectMany(static sources => sources);

    // An unrecognized rule maps to the composite source and fails closed instead of being treated as dependency-free.
    public static IReadOnlyList<string> RequiredSourceIds(string rule)
        => SourcesByRule.GetValueOrDefault(rule) ?? [EvidencePostureVocabulary.SourceIds.Findings];

    public static bool Recognizes(string rule) => SourcesByRule.ContainsKey(rule);

    public static IReadOnlyList<string> RequiredSourceIds(OpsFinding finding)
        => finding.Rule == OpsFindingsService.RulePlatformReleaseRuntimeDivergence
            && finding.EvidenceRefs.Contains(OpsFindingsService.ManagedComposeReleaseEvidence, StringComparer.Ordinal)
            ? [EvidencePostureVocabulary.SourceIds.FindingsControlPlane, ManagedComposeObserver.SourceId]
            : RequiredSourceIds(finding.Rule);

    public static bool TryGetActionableRequiredSources(
        OpsFindingsEvaluation evaluation,
        OpsFinding finding,
        out EvidenceSourceEnvelope[] requiredSources)
    {
        var requiredSourceIds = RequiredSourceIds(finding);
        requiredSources = evaluation.Posture.Sources
            .Where(source => requiredSourceIds.Contains(source.SourceId, StringComparer.Ordinal))
            .ToArray();
        return requiredSources.Length == requiredSourceIds.Count &&
            requiredSources.All(EvidencePostureFactory.IsActionable);
    }
}

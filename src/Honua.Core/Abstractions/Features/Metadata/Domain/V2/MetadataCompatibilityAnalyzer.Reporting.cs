// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;


public static partial class MetadataCompatibilityAnalyzer
{
    private static MetadataAffectedDependent[] BuildAffectedDependents(
        MetadataReleasePackage package,
        MetadataV2GraphSnapshot targetSnapshot,
        HashSet<string> changedSemanticIds,
        IReadOnlyList<MetadataCompatibilityFinding> findings)
    {
        var states = new Dictionary<string, DependentState>(StringComparer.Ordinal);

        foreach (var entry in package.Entries)
        {
            foreach (var dependentId in entry.DependentSemanticIds)
            {
                AddDependent(states, targetSnapshot, dependentId, entry.SemanticId, "release-package-dependent", "Declared release package dependent.", SeverityFor(entry.SemanticId, findings));
            }
        }

        foreach (var resourceId in changedSemanticIds)
        {
            foreach (var publication in targetSnapshot.Index.PublicationsByResource[resourceId])
            {
                AddDependent(states, targetSnapshot, publication.Metadata.Id, resourceId, "publication-by-resource", "Publication exposes a changed resource.", SeverityFor(resourceId, findings));
                AddDependent(states, targetSnapshot, publication.ServiceId, publication.Metadata.Id, "service-by-publication", "Service exposes an affected publication.", SeverityFor(resourceId, findings));
            }

            foreach (var publication in targetSnapshot.Index.PublicationsByService[resourceId])
            {
                AddDependent(states, targetSnapshot, publication.Metadata.Id, resourceId, "publication-by-service", "Publication belongs to a changed service.", SeverityFor(resourceId, findings));
            }
        }

        foreach (var resource in targetSnapshot.Graph.Resources)
        {
            foreach (var relationship in resource.Relationships.Where(relationship => changedSemanticIds.Contains(relationship.RelatedResourceId)))
            {
                AddDependent(states, targetSnapshot, resource.Metadata.Id, relationship.RelatedResourceId, "resource-relationship", "Resource declares a relationship to a changed resource.", SeverityFor(relationship.RelatedResourceId, findings));
            }

            foreach (var styleResourceId in resource.StyleResourceIds.Where(changedSemanticIds.Contains))
            {
                AddDependent(states, targetSnapshot, resource.Metadata.Id, styleResourceId, "style-resource", "Resource references a changed style resource.", SeverityFor(styleResourceId, findings));
            }
        }

        foreach (var profile in targetSnapshot.Graph.ProjectionProfiles)
        {
            foreach (var required in profile.RequiredSemantics.Where(changedSemanticIds.Contains))
            {
                AddDependent(states, targetSnapshot, profile.Metadata.Id, required, "projection-required-semantics", "Projection profile requires a changed semantic.", SeverityFor(required, findings));
            }
        }

        foreach (var role in targetSnapshot.Graph.Roles)
        {
            foreach (var policyId in role.PolicyIds.Where(changedSemanticIds.Contains))
            {
                AddDependent(states, targetSnapshot, role.Metadata.Id, policyId, "role-policy", "Role references a changed policy.", SeverityFor(policyId, findings));
            }
        }

        return states.Values
            .OrderBy(static state => state.SemanticId, StringComparer.Ordinal)
            .ThenBy(static state => state.Reason, StringComparer.Ordinal)
            .Select(static state => state.ToDependent())
            .ToArray();
    }

    private static void AddDependent(
        Dictionary<string, DependentState> states,
        MetadataV2GraphSnapshot snapshot,
        string semanticId,
        string viaSemanticId,
        string relationshipKind,
        string reason,
        MetadataCompatibilityFindingSeverity severity)
    {
        if (string.IsNullOrWhiteSpace(semanticId))
        {
            return;
        }

        var key = string.Concat(semanticId, "|", reason);
        if (states.TryGetValue(key, out var existing))
        {
            if (SeverityRank(severity) > SeverityRank(existing.ImpactSeverity))
            {
                states[key] = existing with { ImpactSeverity = severity };
            }
            return;
        }

        var artifact = ResolveArtifact(snapshot, semanticId);
        states[key] = new DependentState(
            semanticId,
            artifact?.Kind ?? MetadataSemanticArtifactKind.Resource,
            artifact?.DisplayName,
            severity,
            reason,
            viaSemanticId,
            relationshipKind);
    }

    private static MetadataCompatibilityFindingSeverity SeverityFor(
        string semanticId,
        IReadOnlyList<MetadataCompatibilityFinding> findings)
    {
        var severity = MetadataCompatibilityFindingSeverity.Info;
        // judgment call: predicate depends on `severity`, which the loop body mutates on each
        // iteration — not a clean .Where() candidate since the filter condition changes as it runs.
        foreach (var finding in (findings).Where(finding => (string.Equals(finding.AffectedSemanticId, semanticId, StringComparison.Ordinal) || string.Equals(finding.AffectedParentSemanticId, semanticId, StringComparison.Ordinal)) && SeverityRank(finding.Severity) > SeverityRank(severity)))
        {
            severity = finding.Severity;
        }

        return severity;
    }

    private static MetadataCompatibilityReport BuildReport(
        MetadataReleasePackage? package,
        string targetEnvironment,
        long? targetRevision,
        string? targetEtag,
        DateTimeOffset generatedAt,
        IReadOnlyList<MetadataCompatibilityFinding> findings,
        IReadOnlyList<MetadataAffectedDependent> dependents,
        IReadOnlyList<MetadataDataScriptEntry> dataScripts,
        int scriptCount)
    {
        var uncoveredErrorCount = findings.Count(static finding =>
            finding.Severity == MetadataCompatibilityFindingSeverity.Error &&
            finding.CoverageState != MetadataCompatibilityCoverageState.CoveredByScript);
        var coveredErrorCount = findings.Count(static finding =>
            finding.Severity == MetadataCompatibilityFindingSeverity.Error &&
            finding.CoverageState == MetadataCompatibilityCoverageState.CoveredByScript);
        var warningCount = findings.Count(static finding => finding.Severity == MetadataCompatibilityFindingSeverity.Warning);
        var hasUnknown = findings.Any(static finding =>
            finding.Code == MetadataCompatibilityCode.StateUnavailable ||
            finding.CoverageState == MetadataCompatibilityCoverageState.Unknown);

        var status = hasUnknown
            ? MetadataCompatibilityStatus.Unknown
            : uncoveredErrorCount > 0
                ? MetadataCompatibilityStatus.Blocked
                : warningCount > 0 || coveredErrorCount > 0
                    ? MetadataCompatibilityStatus.Warning
                    : MetadataCompatibilityStatus.Ready;

        return new MetadataCompatibilityReport
        {
            TargetEnvironment = targetEnvironment,
            ReleasePackageId = package?.PackageId,
            PackageKey = package?.Metadata.Name,
            SourceEnvironment = package?.SourceEnvironment,
            SourceRevision = package?.SourceRevision,
            SourceEtag = package?.SourceEtag,
            TargetRevision = targetRevision,
            TargetEtag = targetEtag,
            GeneratedAt = generatedAt,
            Status = status,
            CanCreatePullRequest = status is not MetadataCompatibilityStatus.Blocked and not MetadataCompatibilityStatus.Unknown,
            CanPromote = status is not MetadataCompatibilityStatus.Blocked and not MetadataCompatibilityStatus.Unknown,
            UncoveredErrorCount = uncoveredErrorCount,
            CoveredErrorCount = coveredErrorCount,
            WarningCount = warningCount,
            ScriptCount = scriptCount,
            Findings = findings
                .OrderBy(static finding => finding.Code, StringComparer.Ordinal)
                .ThenBy(static finding => finding.AffectedParentSemanticId, StringComparer.Ordinal)
                .ThenBy(static finding => finding.AffectedSemanticId, StringComparer.Ordinal)
                .ToArray(),
            AffectedDependents = dependents,
            RollbackReadiness = ClassifyRollback(findings, dataScripts),
        };
    }

    private static MetadataRollbackReadiness ClassifyRollback(
        IReadOnlyList<MetadataCompatibilityFinding> findings,
        IReadOnlyList<MetadataDataScriptEntry> dataScripts)
    {
        if (findings.Any(static finding =>
            finding.Code == MetadataCompatibilityCode.TargetEnvironmentNotAllowed))
        {
            return Rollback(
                MetadataRollbackReadinessClassification.Manual,
                "Target environment is not included in the release package's declared target environments.",
                requiresManualAction: true);
        }

        if (findings.Any(static finding =>
            finding.Code == MetadataCompatibilityCode.StateUnavailable ||
            finding.Code == MetadataCompatibilityCode.ScriptBeforeContractMismatch ||
            finding.CoverageState == MetadataCompatibilityCoverageState.Unknown))
        {
            return Rollback(
                MetadataRollbackReadinessClassification.Manual,
                "Rollback readiness cannot be determined while state, metadata coverage, or script applicability is unknown.",
                requiresManualAction: true);
        }

        var uncoveredErrors = findings.Where(static finding =>
            finding.Severity == MetadataCompatibilityFindingSeverity.Error &&
            finding.CoverageState != MetadataCompatibilityCoverageState.CoveredByScript).ToArray();
        if (uncoveredErrors.Length > 0 && uncoveredErrors.Any(static finding => IsDataImpacting(finding.Code)))
        {
            return Rollback(
                MetadataRollbackReadinessClassification.Manual,
                "Uncovered data-impacting errors require manual rollback planning.",
                requiresManualAction: true);
        }

        var coveredScripts = findings
            .Where(static finding => finding.CoverageState == MetadataCompatibilityCoverageState.CoveredByScript)
            .Select(static finding => finding.CoveringScriptId)
            .Where(static scriptId => !string.IsNullOrWhiteSpace(scriptId))
            .Distinct(StringComparer.Ordinal)
            .Cast<string>()
            .ToArray();
        if (coveredScripts.Length > 0)
        {
            var reversibleScriptIds = dataScripts
                .Where(script => script.Reversible)
                .Select(script => script.ScriptId)
                .ToHashSet(StringComparer.Ordinal);
            if (coveredScripts.Any(scriptId => !reversibleScriptIds.Contains(scriptId)))
            {
                return Rollback(
                    MetadataRollbackReadinessClassification.SnapshotRequired,
                    "At least one covering data script is not declared reversible.",
                    requiresSnapshot: true,
                    scriptIds: coveredScripts);
            }

            return Rollback(
                MetadataRollbackReadinessClassification.ScriptReversible,
                "Data-impacting findings are covered by declared scripts and require script rollback review.",
                scriptIds: coveredScripts);
        }

        if (findings.Any(static finding =>
            finding.Code is MetadataCompatibilityCode.ServiceRouteChanged or
                MetadataCompatibilityCode.ServiceTypeMismatch or
                MetadataCompatibilityCode.PublicationRouteChanged or
                MetadataCompatibilityCode.PublicationTypeMismatch))
        {
            return Rollback(
                MetadataRollbackReadinessClassification.ServiceRevision,
                "Service or publication identity changed and should be rolled back through a service revision.");
        }

        return Rollback(
            MetadataRollbackReadinessClassification.MetadataOnly,
            "Only Metadata v2 graph/package state is required for rollback.");
    }

    private static MetadataRollbackReadiness Rollback(
        MetadataRollbackReadinessClassification classification,
        string reason,
        bool requiresSnapshot = false,
        bool requiresManualAction = false,
        IReadOnlyList<string>? scriptIds = null)
        => new()
        {
            Classification = classification,
            Reason = reason,
            RequiresSnapshot = requiresSnapshot,
            RequiresManualAction = requiresManualAction,
            ScriptIds = scriptIds ?? Array.Empty<string>(),
        };

    private static bool IsDataImpacting(string code)
        => code is MetadataCompatibilityCode.ResourceMissing or
            MetadataCompatibilityCode.ResourceTypeMismatch or
            MetadataCompatibilityCode.FieldMissing or
            MetadataCompatibilityCode.FieldTypeMismatch or
            MetadataCompatibilityCode.FieldNullabilityMismatch or
            MetadataCompatibilityCode.IdentifierMissing or
            MetadataCompatibilityCode.SpatialGeometryTypeMismatch or
            MetadataCompatibilityCode.SpatialCrsMismatch or
            MetadataCompatibilityCode.TemporalFieldMismatch or
            MetadataCompatibilityCode.StorageBindingMissing or
            MetadataCompatibilityCode.StorageTypeMismatch or
            MetadataCompatibilityCode.StorageCapabilityMissing;
}

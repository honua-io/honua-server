// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;


public static partial class MetadataCompatibilityAnalyzer
{
    private const string DomainIdKey = "domainId";
    private const string DomainKey = "domain";
    private const string DomainsKey = "domains";
    private const string IndexNameKey = "indexName";
    private const string IndexKey = "index";
    private const string IndexesKey = "indexes";
    private const string IndexedKey = "indexed";

    public static MetadataCompatibilityReport CreateUnavailableReport(
        MetadataReleasePackage? package,
        string targetEnvironment,
        DateTimeOffset generatedAt,
        string affectedSemanticId,
        string expected,
        string actual,
        string message,
        int scriptCount)
    {
        ArgumentNullException.ThrowIfNull(targetEnvironment);
        ArgumentNullException.ThrowIfNull(affectedSemanticId);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(message);

        var finding = new MetadataCompatibilityFinding
        {
            Code = MetadataCompatibilityCode.StateUnavailable,
            Severity = MetadataCompatibilityFindingSeverity.Error,
            Kind = MetadataCompatibilityFindingKind.State,
            AffectedSemanticId = affectedSemanticId,
            AffectedSemanticKind = MetadataSemanticArtifactKind.Resource,
            Message = message,
            Expected = Value("state", expected),
            Actual = Value("state", actual),
            RequiredAction = MetadataCompatibilityRequiredAction.ResolveState,
            CoverageState = MetadataCompatibilityCoverageState.Unknown,
        };

        return BuildReport(
            package,
            targetEnvironment.Trim(),
            targetRevision: null,
            targetEtag: null,
            generatedAt,
            [finding],
            Array.Empty<MetadataAffectedDependent>(),
            Array.Empty<MetadataDataScriptEntry>(),
            scriptCount);
    }

    public static MetadataCompatibilityReport CreateDisallowedTargetReport(
        MetadataReleasePackage package,
        string targetEnvironment,
        (DateTimeOffset GeneratedAt, int ScriptCount) reportContext)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(targetEnvironment);

        var normalizedTarget = targetEnvironment.Trim();
        var finding = BuildDisallowedTargetFinding(package, normalizedTarget);
        return BuildReport(
            package,
            normalizedTarget,
            targetRevision: null,
            targetEtag: null,
            reportContext.GeneratedAt,
            [finding],
            Array.Empty<MetadataAffectedDependent>(),
            Array.Empty<MetadataDataScriptEntry>(),
            reportContext.ScriptCount);
    }

    private static MetadataCompatibilityFinding BuildDisallowedTargetFinding(
        MetadataReleasePackage package,
        string normalizedTarget)
    {
        var allowedTargets = package.TargetEnvironments is { Count: > 0 }
            ? string.Join(", ", package.TargetEnvironments)
            : "<none>";
        var affectedId = string.IsNullOrWhiteSpace(package.Metadata.Id)
            ? package.PackageId.ToString("D")
            : package.Metadata.Id;
        return Finding(
            MetadataCompatibilityCode.TargetEnvironmentNotAllowed,
            MetadataCompatibilityFindingSeverity.Error,
            MetadataCompatibilityFindingKind.State,
            affectedId,
            MetadataSemanticArtifactKind.Resource,
            null,
            package.Metadata.Title ?? package.Metadata.Name,
            $"Target environment '{normalizedTarget}' is not included in the release package's declared target environments ({allowedTargets}).",
            Value("targetEnvironments", allowedTargets),
            Value("targetEnvironment", normalizedTarget),
            MetadataCompatibilityRequiredAction.ManualReview,
            MetadataCompatibilityCoverageState.Uncovered);
    }

    public static MetadataCompatibilityReport Analyze(
        MetadataReleasePackage package,
        MetadataV2GraphSnapshot sourceSnapshot,
        MetadataV2GraphSnapshot targetSnapshot,
        IReadOnlyList<MetadataDataScriptEntry> dataScripts,
        DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(sourceSnapshot);
        ArgumentNullException.ThrowIfNull(targetSnapshot);
        dataScripts ??= Array.Empty<MetadataDataScriptEntry>();

        var findings = new List<MetadataCompatibilityFinding>();
        var changedSemanticIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in package.Entries)
        {
            var sourceArtifact = ResolveArtifact(sourceSnapshot, entry);
            if (sourceArtifact is null)
            {
                findings.Add(Finding(
                    MetadataCompatibilityCode.StateUnavailable,
                    MetadataCompatibilityFindingSeverity.Error,
                    MetadataCompatibilityFindingKind.State,
                    entry.SemanticId,
                    entry.ArtifactKind,
                    null,
                    null,
                    "The release package entry cannot be resolved in the source graph snapshot.",
                    Value("source", entry.SemanticId),
                    Value("source", "missing"),
                    MetadataCompatibilityRequiredAction.ResolveState,
                    MetadataCompatibilityCoverageState.Unknown));
                continue;
            }

            changedSemanticIds.Add(entry.SemanticId);
            if (sourceArtifact.ParentResource is not null)
            {
                changedSemanticIds.Add(sourceArtifact.ParentResource.Metadata.Id);
            }

            switch (sourceArtifact.Kind)
            {
                case MetadataSemanticArtifactKind.Resource:
                    CompareResource(sourceArtifact.Resource!, sourceSnapshot, targetSnapshot, findings);
                    break;
                case MetadataSemanticArtifactKind.Field:
                    CompareFieldEntry(sourceArtifact.ParentResource!, sourceArtifact.Field!, targetSnapshot, findings);
                    break;
                case MetadataSemanticArtifactKind.Service:
                    CompareService(sourceArtifact.Service!, targetSnapshot, findings);
                    break;
                case MetadataSemanticArtifactKind.Publication:
                    ComparePublication(sourceArtifact.Publication!, targetSnapshot, findings);
                    break;
                case MetadataSemanticArtifactKind.Catalog:
                    CompareCatalog(sourceArtifact.Catalog!, targetSnapshot, findings);
                    break;
                case MetadataSemanticArtifactKind.Policy:
                    ComparePolicy(sourceArtifact.Policy!, targetSnapshot, findings);
                    break;
                case MetadataSemanticArtifactKind.Role:
                    CompareRole(sourceArtifact.Role!, targetSnapshot, findings);
                    break;
            }
        }

        findings = ApplyDataScriptCoverage(findings, targetSnapshot, dataScripts);
        var dependents = BuildAffectedDependents(package, targetSnapshot, changedSemanticIds, findings);
        return BuildReport(
            package,
            targetSnapshot.Graph.Environment,
            targetSnapshot.Revision,
            targetSnapshot.Etag,
            generatedAt,
            findings,
            dependents,
            dataScripts,
            dataScripts.Count);
    }

}

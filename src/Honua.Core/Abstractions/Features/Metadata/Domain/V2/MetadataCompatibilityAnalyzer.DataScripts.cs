// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;

public static partial class MetadataCompatibilityAnalyzer
{
    private static List<MetadataCompatibilityFinding> ApplyDataScriptCoverage(
        List<MetadataCompatibilityFinding> findings,
        MetadataV2GraphSnapshot targetSnapshot,
        IReadOnlyList<MetadataDataScriptEntry> dataScripts,
        IReadOnlyList<string> packageTargets,
        string targetEnvironment)
    {
        if (dataScripts.Count == 0)
        {
            return findings;
        }

        var updated = new List<MetadataCompatibilityFinding>(findings.Count);
        var scriptMismatchFindings = new List<MetadataCompatibilityFinding>();

        foreach (var finding in findings)
        {
            if (!IsCoverable(finding))
            {
                updated.Add(finding);
                continue;
            }

            var covered = false;
            var candidateMismatchFindings = new List<MetadataCompatibilityFinding>();
            var candidateMismatchKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var script in dataScripts)
            {
                if (!AppliesToTarget(script, targetEnvironment) ||
                    !AfterContractCovers(script.AfterContract, finding, targetSnapshot))
                {
                    continue;
                }

                if (BeforeContractMatches(script.BeforeContract, finding, targetSnapshot))
                {
                    updated.Add(finding with
                    {
                        CoverageState = MetadataCompatibilityCoverageState.CoveredByScript,
                        CoveringScriptId = script.ScriptId,
                        CoverageNotes = "Declared after-contract satisfies the requirement and before-contract matches target state.",
                        RequiredAction = MetadataCompatibilityRequiredAction.RunDataScript,
                    });
                    covered = true;
                    break;
                }

                var key = string.Concat(script.ScriptId, "|", finding.Code, "|", finding.AffectedSemanticId);
                if (candidateMismatchKeys.Add(key))
                {
                    candidateMismatchFindings.Add(Finding(
                        MetadataCompatibilityCode.ScriptBeforeContractMismatch,
                        MetadataCompatibilityFindingSeverity.Error,
                        MetadataCompatibilityFindingKind.Script,
                        finding.AffectedSemanticId,
                        finding.AffectedSemanticKind,
                        finding.AffectedParentSemanticId,
                        finding.DisplayName,
                        "A data script declares an after-contract that could cover this finding, but its before-contract does not match the target state.",
                        Value("scriptId", script.ScriptId),
                        Value("beforeContract", "mismatch"),
                        MetadataCompatibilityRequiredAction.ManualReview,
                        MetadataCompatibilityCoverageState.Uncovered));
                }
            }

            if (!covered)
            {
                updated.Add(finding);
                scriptMismatchFindings.AddRange(candidateMismatchFindings);
            }
        }

        updated.AddRange(scriptMismatchFindings);
        return updated
            .OrderBy(static finding => finding.Code, StringComparer.Ordinal)
            .ThenBy(static finding => finding.AffectedSemanticId, StringComparer.Ordinal)
            .ThenBy(static finding => finding.AffectedParentSemanticId, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsCoverable(MetadataCompatibilityFinding finding)
        => finding.Severity == MetadataCompatibilityFindingSeverity.Error &&
            finding.CoverageState == MetadataCompatibilityCoverageState.Uncovered;

    private static bool AppliesToTarget(MetadataDataScriptEntry script, string targetEnvironment)
        => string.IsNullOrWhiteSpace(script.TargetEnvironment) ||
            string.Equals(script.TargetEnvironment.Trim(), targetEnvironment, StringComparison.OrdinalIgnoreCase);

    private static bool AfterContractCovers(
        MetadataDataScriptContract? contract,
        MetadataCompatibilityFinding finding,
        MetadataV2GraphSnapshot targetSnapshot)
    {
        if (contract is null)
        {
            return false;
        }

        return finding.Code switch
        {
            MetadataCompatibilityCode.ResourceMissing => ResourceContractSatisfies(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.ResourceTypeMismatch => FindArtifactContract(contract, finding)?.ResourceType?.ToString() == finding.Expected.Value,
            MetadataCompatibilityCode.FieldMissing or
            MetadataCompatibilityCode.FieldTypeMismatch or
            MetadataCompatibilityCode.FieldNullabilityMismatch or
            MetadataCompatibilityCode.IdentifierMissing => FieldContractSatisfies(FindResourceContract(contract, finding), finding),
            MetadataCompatibilityCode.SpatialGeometryTypeMismatch or
            MetadataCompatibilityCode.SpatialCrsMismatch => SpatialContractSatisfies(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.TemporalFieldMismatch => TemporalContractSatisfies(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.StorageBindingMissing or
            MetadataCompatibilityCode.StorageTypeMismatch or
            MetadataCompatibilityCode.StorageCapabilityMissing => StorageContractSatisfies(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.ServiceMissing => ServiceContractSatisfies(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.ServiceTypeMismatch => FindArtifactContract(contract, finding)?.ServiceType?.ToString() == finding.Expected.Value,
            MetadataCompatibilityCode.ServiceProtocolMissing => FindArtifactContract(contract, finding)?.Capabilities.Contains(finding.Expected.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase) == true,
            MetadataCompatibilityCode.PublicationMissing => PublicationContractSatisfies(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.PublicationTypeMismatch => FindArtifactContract(contract, finding)?.PublicationType?.ToString() == finding.Expected.Value,
            MetadataCompatibilityCode.PublicationFormatMissing => FindArtifactContract(contract, finding)?.SupportedFormats.Contains(finding.Expected.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase) == true,
            MetadataCompatibilityCode.PublicationCapabilityMissing => FindArtifactContract(contract, finding)?.Capabilities.Contains(finding.Expected.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase) == true,
            MetadataCompatibilityCode.PolicyReferenceMissing => PolicyReferenceAfterContractCovers(contract, finding, targetSnapshot),
            _ => false,
        };
    }

    private static bool BeforeContractMatches(
        MetadataDataScriptContract? contract,
        MetadataCompatibilityFinding finding,
        MetadataV2GraphSnapshot targetSnapshot)
    {
        if (contract is null)
        {
            return false;
        }

        return finding.Code switch
        {
            MetadataCompatibilityCode.ResourceMissing or
            MetadataCompatibilityCode.ServiceMissing or
            MetadataCompatibilityCode.PublicationMissing =>
                FindArtifactContract(contract, finding)?.Exists == false && !TargetArtifactExists(targetSnapshot, finding),
            MetadataCompatibilityCode.PolicyReferenceMissing =>
                PolicyReferenceBeforeContractMatches(contract, finding, targetSnapshot),
            MetadataCompatibilityCode.ResourceTypeMismatch =>
                FindArtifactContract(contract, finding)?.ResourceType?.ToString() == finding.Actual.Value,
            MetadataCompatibilityCode.FieldMissing =>
                FindFieldContract(FindResourceContract(contract, finding), finding)?.Exists == false,
            MetadataCompatibilityCode.FieldTypeMismatch =>
                string.Equals(FindFieldContract(FindResourceContract(contract, finding), finding)?.Type, finding.Actual.Value, StringComparison.OrdinalIgnoreCase),
            MetadataCompatibilityCode.FieldNullabilityMismatch =>
                BoolToString(FindFieldContract(FindResourceContract(contract, finding), finding)?.Nullable) == finding.Actual.Value,
            MetadataCompatibilityCode.IdentifierMissing =>
                IdentifierBeforeContractMatches(FindFieldContract(FindResourceContract(contract, finding), finding), finding, targetSnapshot),
            MetadataCompatibilityCode.SpatialGeometryTypeMismatch or
            MetadataCompatibilityCode.SpatialCrsMismatch =>
                SpatialContractMatchesActual(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.TemporalFieldMismatch =>
                TemporalContractMatchesActual(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.StorageBindingMissing =>
                StorageBindingBeforeContractMatches(FindArtifactContract(contract, finding)),
            MetadataCompatibilityCode.StorageTypeMismatch =>
                FindArtifactContract(contract, finding)?.Storage?.StorageType?.ToString() == finding.Actual.Value,
            MetadataCompatibilityCode.StorageCapabilityMissing =>
                StorageContractMatchesMissingCapability(FindArtifactContract(contract, finding), finding),
            MetadataCompatibilityCode.ServiceTypeMismatch =>
                FindArtifactContract(contract, finding)?.ServiceType?.ToString() == finding.Actual.Value,
            MetadataCompatibilityCode.ServiceProtocolMissing =>
                FindArtifactContract(contract, finding)?.Capabilities.Contains(finding.Expected.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase) == false,
            MetadataCompatibilityCode.PublicationTypeMismatch =>
                FindArtifactContract(contract, finding)?.PublicationType?.ToString() == finding.Actual.Value,
            MetadataCompatibilityCode.PublicationFormatMissing =>
                FindArtifactContract(contract, finding)?.SupportedFormats.Contains(finding.Expected.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase) == false,
            MetadataCompatibilityCode.PublicationCapabilityMissing =>
                FindArtifactContract(contract, finding)?.Capabilities.Contains(finding.Expected.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase) == false,
            _ => false,
        };
    }

    private static bool PolicyReferenceAfterContractCovers(
        MetadataDataScriptContract contract,
        MetadataCompatibilityFinding finding,
        MetadataV2GraphSnapshot targetSnapshot)
    {
        if (!string.Equals(finding.Expected.Label, "policy", StringComparison.Ordinal))
        {
            return FindArtifactContract(contract, finding)?.Exists == true;
        }

        return finding.Expected.Value is { Length: > 0 } policyId &&
            !targetSnapshot.Index.PoliciesById.ContainsKey(policyId) &&
            FindPolicyContract(contract, finding)?.Exists == true;
    }

    private static MetadataScriptResourceContract? FindPolicyContract(
        MetadataDataScriptContract contract,
        MetadataCompatibilityFinding finding)
        => string.IsNullOrWhiteSpace(finding.Expected.Value)
            ? null
            : contract.Resources.FirstOrDefault(resource =>
                string.Equals(resource.SemanticId, finding.Expected.Value, StringComparison.Ordinal) &&
                resource.SemanticKind == MetadataSemanticArtifactKind.Policy);

    private static bool PolicyReferenceBeforeContractMatches(
        MetadataDataScriptContract contract,
        MetadataCompatibilityFinding finding,
        MetadataV2GraphSnapshot targetSnapshot)
    {
        if (!string.Equals(finding.Expected.Label, "policy", StringComparison.Ordinal))
        {
            return FindArtifactContract(contract, finding)?.Exists == false &&
                !TargetArtifactExists(targetSnapshot, finding);
        }

        return finding.Expected.Value is { Length: > 0 } policyId &&
            !targetSnapshot.Index.PoliciesById.ContainsKey(policyId) &&
            FindPolicyContract(contract, finding)?.Exists == false;
    }

    private static bool IdentifierBeforeContractMatches(
        MetadataScriptFieldContract? field,
        MetadataCompatibilityFinding finding,
        MetadataV2GraphSnapshot targetSnapshot)
    {
        if (field is null)
        {
            return false;
        }

        if (!TargetFieldExists(targetSnapshot, finding))
        {
            return field.Exists == false;
        }

        return field.Exists != false && !HasPrimaryIdentifierRole(field.SemanticRoles);
    }

    private static bool TargetFieldExists(MetadataV2GraphSnapshot targetSnapshot, MetadataCompatibilityFinding finding)
    {
        if (finding.AffectedParentSemanticId is not { Length: > 0 } parentId ||
            !targetSnapshot.Index.ResourcesById.TryGetValue(parentId, out var resource))
        {
            return false;
        }

        finding.Expected.Details.TryGetValue("fieldName", out var fieldName);
        return FindMatchingField(resource, finding.AffectedSemanticId, fieldName) is not null;
    }

    private static bool HasPrimaryIdentifierRole(IReadOnlyList<string> semanticRoles)
        => semanticRoles.Contains("id.primary", StringComparer.OrdinalIgnoreCase) ||
            semanticRoles.Contains("identifier.primary", StringComparer.OrdinalIgnoreCase);
}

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
                    !AfterContractCovers(script.AfterContract, finding))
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

    private static bool AfterContractCovers(MetadataDataScriptContract? contract, MetadataCompatibilityFinding finding)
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
            MetadataCompatibilityCode.PolicyReferenceMissing => FindArtifactContract(contract, finding)?.Exists == true,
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
            MetadataCompatibilityCode.PublicationMissing or
            MetadataCompatibilityCode.PolicyReferenceMissing =>
                FindArtifactContract(contract, finding)?.Exists == false && !TargetArtifactExists(targetSnapshot, finding),
            MetadataCompatibilityCode.ResourceTypeMismatch =>
                FindArtifactContract(contract, finding)?.ResourceType?.ToString() == finding.Actual.Value,
            MetadataCompatibilityCode.FieldMissing =>
                FindFieldContract(FindResourceContract(contract, finding), finding)?.Exists == false,
            MetadataCompatibilityCode.FieldTypeMismatch =>
                string.Equals(FindFieldContract(FindResourceContract(contract, finding), finding)?.Type, finding.Actual.Value, StringComparison.OrdinalIgnoreCase),
            MetadataCompatibilityCode.FieldNullabilityMismatch =>
                BoolToString(FindFieldContract(FindResourceContract(contract, finding), finding)?.Nullable) == finding.Actual.Value,
            MetadataCompatibilityCode.IdentifierMissing =>
                FindFieldContract(FindResourceContract(contract, finding), finding)?.Exists == false,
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

    private static bool StorageContractMatchesMissingCapability(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
        => !string.IsNullOrWhiteSpace(finding.Expected.Value) &&
            contract?.Storage is not null &&
            !contract.Storage.Capabilities.Any(capability =>
                string.Equals(capability.ToString(), finding.Expected.Value, StringComparison.Ordinal));

    private static bool StorageBindingBeforeContractMatches(MetadataScriptResourceContract? contract)
        => contract is not null && contract.Storage is null;

    private static bool TargetArtifactExists(MetadataV2GraphSnapshot targetSnapshot, MetadataCompatibilityFinding finding)
        => finding.AffectedSemanticKind switch
        {
            MetadataSemanticArtifactKind.Resource => targetSnapshot.Index.ResourcesById.ContainsKey(finding.AffectedSemanticId),
            MetadataSemanticArtifactKind.Service => targetSnapshot.Index.ServicesById.ContainsKey(finding.AffectedSemanticId),
            MetadataSemanticArtifactKind.Publication => targetSnapshot.Index.PublicationsById.ContainsKey(finding.AffectedSemanticId),
            MetadataSemanticArtifactKind.Catalog => targetSnapshot.Index.CatalogsById.ContainsKey(finding.AffectedSemanticId),
            MetadataSemanticArtifactKind.Policy => targetSnapshot.Index.PoliciesById.ContainsKey(finding.AffectedSemanticId),
            MetadataSemanticArtifactKind.Role => targetSnapshot.Index.RolesById.ContainsKey(finding.AffectedSemanticId),
            MetadataSemanticArtifactKind.Field => finding.AffectedParentSemanticId is { Length: > 0 } parentId &&
                targetSnapshot.Index.ResourcesById.TryGetValue(parentId, out var resource) &&
                resource.SchemaFields.Any(field => string.Equals(GetFieldSemanticId(resource, field), finding.AffectedSemanticId, StringComparison.Ordinal)),
            _ => false,
        };

    private static MetadataScriptResourceContract? FindArtifactContract(
        MetadataDataScriptContract contract,
        MetadataCompatibilityFinding finding)
        => contract.Resources.FirstOrDefault(resource =>
            string.Equals(resource.SemanticId, finding.AffectedSemanticId, StringComparison.Ordinal) &&
            resource.SemanticKind == finding.AffectedSemanticKind);

    private static MetadataScriptResourceContract? FindResourceContract(
        MetadataDataScriptContract contract,
        MetadataCompatibilityFinding finding)
    {
        var resourceId = finding.AffectedParentSemanticId ?? finding.AffectedSemanticId;
        return contract.Resources.FirstOrDefault(resource =>
            string.Equals(resource.SemanticId, resourceId, StringComparison.Ordinal) &&
            resource.SemanticKind == MetadataSemanticArtifactKind.Resource);
    }

    private static bool ResourceContractSatisfies(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
        => contract?.Exists == true &&
            contract.ResourceType?.ToString() == finding.Expected.Value;

    private static bool ServiceContractSatisfies(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
    {
        if (contract?.Exists != true ||
            contract.ServiceType?.ToString() != finding.Expected.Value)
        {
            return false;
        }

        if (!ContractDetailMatches(contract.Route, finding.Expected.Details, "route"))
        {
            return false;
        }

        return ContractContainsAll(
            contract.Capabilities,
            finding.Expected.Details,
            "enabledProtocols");
    }

    private static bool PublicationContractSatisfies(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
    {
        if (contract?.Exists != true ||
            contract.PublicationType?.ToString() != finding.Expected.Value)
        {
            return false;
        }

        return ContractDetailMatches(contract.ResourceId, finding.Expected.Details, "resourceId") &&
            ContractDetailMatches(contract.ServiceId, finding.Expected.Details, "serviceId") &&
            ContractDetailMatches(contract.Path, finding.Expected.Details, "path") &&
            ContractDetailMatches(contract.ServiceLocalId, finding.Expected.Details, "serviceLocalId") &&
            ContractDetailMatches(contract.LayerIndex?.ToString(CultureInfo.InvariantCulture), finding.Expected.Details, "layerIndex") &&
            ContractContainsAll(contract.SupportedFormats, finding.Expected.Details, "supportedFormats") &&
            ContractContainsAll(contract.Capabilities, finding.Expected.Details, "capabilities");
    }

    private static bool FieldContractSatisfies(
        MetadataScriptResourceContract? resourceContract,
        MetadataCompatibilityFinding finding)
    {
        var field = FindFieldContract(resourceContract, finding);
        if (field is null || field.Exists == false)
        {
            return false;
        }

        if (finding.Expected.Details.TryGetValue("type", out var type) &&
            !string.Equals(field.Type, type, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (finding.Expected.Details.TryGetValue("nullable", out var nullable) &&
            BoolToString(field.Nullable) != nullable)
        {
            return false;
        }

        if (finding.Code == MetadataCompatibilityCode.IdentifierMissing)
        {
            return field.SemanticRoles.Contains("id.primary", StringComparer.OrdinalIgnoreCase) ||
                field.SemanticRoles.Contains("identifier.primary", StringComparer.OrdinalIgnoreCase);
        }

        return true;
    }

    private static MetadataScriptFieldContract? FindFieldContract(
        MetadataScriptResourceContract? resourceContract,
        MetadataCompatibilityFinding finding)
    {
        if (resourceContract is null)
        {
            return null;
        }

        finding.Expected.Details.TryGetValue("fieldName", out var fieldName);
        finding.Expected.Details.TryGetValue("semanticId", out var semanticId);
        return resourceContract.Fields.FirstOrDefault(field =>
            (!string.IsNullOrWhiteSpace(semanticId) &&
             string.Equals(field.SemanticId, semanticId, StringComparison.Ordinal)) ||
            (!string.IsNullOrWhiteSpace(fieldName) &&
             string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool SpatialContractSatisfies(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
    {
        if (contract?.Spatial is null)
        {
            return false;
        }

        return finding.Code switch
        {
            MetadataCompatibilityCode.SpatialGeometryTypeMismatch =>
                string.Equals(contract.Spatial.GeometryType, finding.Expected.Value, StringComparison.OrdinalIgnoreCase),
            MetadataCompatibilityCode.SpatialCrsMismatch =>
                contract.Spatial.Srid?.ToString(CultureInfo.InvariantCulture) == finding.Expected.Value,
            _ => false,
        };
    }

    private static bool SpatialContractMatchesActual(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
    {
        if (contract?.Spatial is null)
        {
            return false;
        }

        return finding.Code switch
        {
            MetadataCompatibilityCode.SpatialGeometryTypeMismatch =>
                string.Equals(contract.Spatial.GeometryType, finding.Actual.Value, StringComparison.OrdinalIgnoreCase),
            MetadataCompatibilityCode.SpatialCrsMismatch =>
                contract.Spatial.Srid?.ToString(CultureInfo.InvariantCulture) == finding.Actual.Value,
            _ => false,
        };
    }

    private static bool TemporalContractSatisfies(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
        => contract?.Temporal is not null &&
            finding.Expected.Details.TryGetValue("startTimeField", out var start) &&
            finding.Expected.Details.TryGetValue("endTimeField", out var end) &&
            finding.Expected.Details.TryGetValue("trackIdField", out var track) &&
            string.Equals(contract.Temporal.StartTimeField ?? string.Empty, start, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(contract.Temporal.EndTimeField ?? string.Empty, end, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(contract.Temporal.TrackIdField ?? string.Empty, track, StringComparison.OrdinalIgnoreCase);

    private static bool TemporalContractMatchesActual(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
        => contract?.Temporal is not null &&
            finding.Actual.Details.TryGetValue("startTimeField", out var start) &&
            finding.Actual.Details.TryGetValue("endTimeField", out var end) &&
            finding.Actual.Details.TryGetValue("trackIdField", out var track) &&
            string.Equals(contract.Temporal.StartTimeField ?? string.Empty, start, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(contract.Temporal.EndTimeField ?? string.Empty, end, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(contract.Temporal.TrackIdField ?? string.Empty, track, StringComparison.OrdinalIgnoreCase);

    private static bool StorageContractSatisfies(
        MetadataScriptResourceContract? contract,
        MetadataCompatibilityFinding finding)
    {
        if (contract?.Storage is null)
        {
            return false;
        }

        return finding.Code switch
        {
            MetadataCompatibilityCode.StorageBindingMissing =>
                ContractDetailMatches(contract.Storage.StorageBindingId, finding.Expected.Value) &&
                ContractDetailMatches(contract.Storage.StorageType?.ToString(), finding.Expected.Details, "storageType") &&
                ContractContainsAll(contract.Storage.Capabilities.Select(static capability => capability.ToString()), finding.Expected.Details, "capabilities"),
            MetadataCompatibilityCode.StorageTypeMismatch => contract.Storage.StorageType?.ToString() == finding.Expected.Value,
            MetadataCompatibilityCode.StorageCapabilityMissing => contract.Storage.Capabilities.Any(capability => capability.ToString() == finding.Expected.Value),
            _ => false,
        };
    }

    private static bool ContractDetailMatches(
        string? actual,
        IReadOnlyDictionary<string, string> expectedDetails,
        string key)
    {
        if (!expectedDetails.TryGetValue(key, out var expected))
        {
            return true;
        }

        return ContractDetailMatches(actual, expected);
    }

    private static bool ContractDetailMatches(string? actual, string? expected)
        => string.Equals(actual ?? string.Empty, expected ?? string.Empty, StringComparison.Ordinal);

    private static bool ContractContainsAll(
        IEnumerable<string> actualValues,
        IReadOnlyDictionary<string, string> expectedDetails,
        string key)
    {
        if (!expectedDetails.TryGetValue(key, out var expected) ||
            string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        var actual = new HashSet<string>(actualValues, StringComparer.OrdinalIgnoreCase);
        foreach (var _ in expected.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(expectedValue => !actual.Contains(expectedValue)))
        {
            return false;
        }

        return true;
    }
}

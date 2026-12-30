// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;


public static partial class MetadataCompatibilityAnalyzer
{
    private static void CompareResource(
        MetadataV2Object source,
        MetadataV2GraphSnapshot sourceSnapshot,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        if (!targetSnapshot.Index.ResourcesById.TryGetValue(source.Metadata.Id, out var target))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.ResourceMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Resource,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target environment is missing a required resource.",
                Value("resourceType", source.Type.ToString()),
                Value("resource", "missing"),
                MetadataCompatibilityRequiredAction.AddResource,
                MetadataCompatibilityCoverageState.Uncovered));
            return;
        }

        if (source.Type != target.Type)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.ResourceTypeMismatch,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Resource,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target resource type does not match the proposed resource type.",
                Value("resourceType", source.Type.ToString()),
                Value("resourceType", target.Type.ToString()),
                MetadataCompatibilityRequiredAction.UpdateResource,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        CompareResourceFields(source, target, findings);
        CompareIdentifiers(source, target, findings);
        CompareSpatial(source, target, findings);
        CompareTemporal(source, target, findings);
        CompareStorage(source, target, sourceSnapshot, targetSnapshot, findings);
        ComparePolicyReferences(source.Metadata.Id, MetadataSemanticArtifactKind.Resource, source.PolicyIds, target.PolicyIds, targetSnapshot, findings);
    }

    private static void CompareResourceFields(
        MetadataV2Object source,
        MetadataV2Object target,
        List<MetadataCompatibilityFinding> findings)
    {
        foreach (var sourceField in source.SchemaFields)
        {
            CompareField(source, sourceField, target, findings);
        }
    }

    private static void CompareFieldEntry(
        MetadataV2Object sourceParent,
        MetadataV2Field sourceField,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        if (!targetSnapshot.Index.ResourcesById.TryGetValue(sourceParent.Metadata.Id, out var targetParent))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.ResourceMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Resource,
                sourceParent.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                sourceParent.Metadata.Title ?? sourceParent.Metadata.Name,
                "The target environment is missing the parent resource for a required field.",
                Value("resourceType", sourceParent.Type.ToString()),
                Value("resource", "missing"),
                MetadataCompatibilityRequiredAction.AddResource,
                MetadataCompatibilityCoverageState.Uncovered));
            return;
        }

        CompareField(sourceParent, sourceField, targetParent, findings);
    }

    private static void CompareField(
        MetadataV2Object sourceResource,
        MetadataV2Field sourceField,
        MetadataV2Object targetResource,
        List<MetadataCompatibilityFinding> findings)
    {
        var fieldSemanticId = GetFieldSemanticId(sourceResource, sourceField);
        var targetField = FindMatchingField(targetResource, sourceField);
        var expectedDetails = FieldDetails(sourceResource, sourceField);

        if (targetField is null)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.FieldMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Field,
                fieldSemanticId,
                MetadataSemanticArtifactKind.Field,
                sourceResource.Metadata.Id,
                sourceField.Title ?? sourceField.Name,
                "The target resource is missing a required field.",
                Value("field", sourceField.Name, expectedDetails),
                Value("field", "missing"),
                MetadataCompatibilityRequiredAction.AddField,
                MetadataCompatibilityCoverageState.Uncovered));
            return;
        }

        if (sourceField.Type != targetField.Type)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.FieldTypeMismatch,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Field,
                fieldSemanticId,
                MetadataSemanticArtifactKind.Field,
                sourceResource.Metadata.Id,
                sourceField.Title ?? sourceField.Name,
                "The target field type does not match the proposed field type.",
                Value("fieldType", sourceField.Type.ToString(), expectedDetails),
                Value("fieldType", targetField.Type.ToString(), FieldDetails(targetResource, targetField)),
                MetadataCompatibilityRequiredAction.UpdateField,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        if (sourceField.Nullable != targetField.Nullable)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.FieldNullabilityMismatch,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Field,
                fieldSemanticId,
                MetadataSemanticArtifactKind.Field,
                sourceResource.Metadata.Id,
                sourceField.Title ?? sourceField.Name,
                "The target field nullability does not match the proposed field nullability.",
                Value("nullable", sourceField.Nullable.ToString(CultureInfo.InvariantCulture), expectedDetails),
                Value("nullable", targetField.Nullable.ToString(CultureInfo.InvariantCulture), FieldDetails(targetResource, targetField)),
                MetadataCompatibilityRequiredAction.UpdateField,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        if (!CompareCanonicalFieldDomain((sourceResource, sourceField), (targetResource, targetField), findings))
        {
            CompareCanonicalFieldTokens(
                sourceResource, sourceField, targetResource, targetField,
                ExtractTokens(sourceField.Extensions, DomainIdKey, DomainKey, DomainsKey),
                ExtractTokens(targetField.Extensions, DomainIdKey, DomainKey, DomainsKey),
                MetadataCompatibilityCode.FieldDomainMismatch, "domain", findings);
        }

        CompareCanonicalFieldTokens(
            sourceResource,
            sourceField,
            targetResource,
            targetField,
            ExtractTokens(sourceField.Extensions, IndexNameKey, IndexKey, IndexesKey, IndexedKey),
            ExtractTokens(targetField.Extensions, IndexNameKey, IndexKey, IndexesKey, IndexedKey),
            MetadataCompatibilityCode.FieldIndexMissing,
            "index",
            findings);
    }

    private static bool CompareCanonicalFieldDomain(
        (MetadataV2Object Resource, MetadataV2Field Field) source,
        (MetadataV2Object Resource, MetadataV2Field Field) target,
        List<MetadataCompatibilityFinding> findings)
    {
        var expectedDomain = source.Field.Domain is null ? string.Empty : FormatFieldDomain(source.Field.Domain);
        var actualDomain = target.Field.Domain is null ? string.Empty : FormatFieldDomain(target.Field.Domain);
        if (string.Equals(expectedDomain, actualDomain, StringComparison.Ordinal))
        {
            return false;
        }

        findings.Add(Finding(
            MetadataCompatibilityCode.FieldDomainMismatch,
            MetadataCompatibilityFindingSeverity.Warning,
            MetadataCompatibilityFindingKind.Field,
            GetFieldSemanticId(source.Resource, source.Field),
            MetadataSemanticArtifactKind.Field,
            source.Resource.Metadata.Id,
            source.Field.Title ?? source.Field.Name,
            "The target field domain metadata does not match the proposed field domain metadata.",
            Value("domain", expectedDomain.Length == 0 ? "none" : expectedDomain, FieldDetails(source.Resource, source.Field)),
            Value("domain", actualDomain.Length == 0 ? "none" : actualDomain, FieldDetails(target.Resource, target.Field)),
            MetadataCompatibilityRequiredAction.UpdateField,
            MetadataCompatibilityCoverageState.NotApplicable));
        return true;
    }

    private static void CompareCanonicalFieldTokens(
        MetadataV2Object sourceResource,
        MetadataV2Field sourceField,
        MetadataV2Object targetResource,
        MetadataV2Field targetField,
        string[] expectedTokens,
        string[] actualTokens,
        string code,
        string label,
        List<MetadataCompatibilityFinding> findings)
    {
        if (expectedTokens.Length == 0)
        {
            return;
        }

        var missing = expectedTokens
            .Where(token => !actualTokens.Contains(token, StringComparer.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missing.Length == 0)
        {
            return;
        }

        findings.Add(Finding(
            code,
            MetadataCompatibilityFindingSeverity.Warning,
            MetadataCompatibilityFindingKind.Field,
            GetFieldSemanticId(sourceResource, sourceField),
            MetadataSemanticArtifactKind.Field,
            sourceResource.Metadata.Id,
            sourceField.Title ?? sourceField.Name,
            $"The target field is missing required canonical {label} metadata.",
            Value(label, string.Join(",", expectedTokens), FieldDetails(sourceResource, sourceField)),
            Value(label, actualTokens.Length == 0 ? "unavailable" : string.Join(",", actualTokens), FieldDetails(targetResource, targetField)),
            MetadataCompatibilityRequiredAction.UpdateField,
            actualTokens.Length == 0 ? MetadataCompatibilityCoverageState.Unknown : MetadataCompatibilityCoverageState.NotApplicable));
    }

    private static void CompareIdentifiers(
        MetadataV2Object source,
        MetadataV2Object target,
        List<MetadataCompatibilityFinding> findings)
    {
        var sourceIdentifier = FindPrimaryIdentifierField(source);
        if (sourceIdentifier is null)
        {
            return;
        }

        var targetIdentifier = FindPrimaryIdentifierField(target);
        if (targetIdentifier is not null &&
            (string.Equals(sourceIdentifier.Name, targetIdentifier.Name, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(GetFieldSemanticId(source, sourceIdentifier), GetFieldSemanticId(target, targetIdentifier), StringComparison.Ordinal)))
        {
            return;
        }

        findings.Add(Finding(
            MetadataCompatibilityCode.IdentifierMissing,
            MetadataCompatibilityFindingSeverity.Error,
            MetadataCompatibilityFindingKind.Identifier,
            GetFieldSemanticId(source, sourceIdentifier),
            MetadataSemanticArtifactKind.Field,
            source.Metadata.Id,
            sourceIdentifier.Title ?? sourceIdentifier.Name,
            "The target resource is missing the required primary identifier field.",
            Value("identifier", sourceIdentifier.Name, FieldDetails(source, sourceIdentifier)),
            Value("identifier", targetIdentifier?.Name ?? "missing"),
            MetadataCompatibilityRequiredAction.UpdateIdentifier,
            MetadataCompatibilityCoverageState.Uncovered));
    }

    private static void CompareSpatial(
        MetadataV2Object source,
        MetadataV2Object target,
        List<MetadataCompatibilityFinding> findings)
    {
        var expectedGeometryType = source.ReadGeometryType();
        if (expectedGeometryType != MetadataV2GeometryType.None)
        {
            var actualGeometryType = target.ReadGeometryType();
            if (actualGeometryType == MetadataV2GeometryType.None)
            {
                findings.Add(Finding(
                    MetadataCompatibilityCode.SpatialGeometryTypeMismatch,
                    MetadataCompatibilityFindingSeverity.Warning,
                    MetadataCompatibilityFindingKind.Spatial,
                    source.Metadata.Id,
                    MetadataSemanticArtifactKind.Resource,
                    null,
                    source.Metadata.Title ?? source.Metadata.Name,
                    "The target resource does not declare comparable geometry type metadata.",
                    Value("geometryType", expectedGeometryType.ToString()),
                    Value("geometryType", "unavailable"),
                    MetadataCompatibilityRequiredAction.UpdateSpatial,
                    MetadataCompatibilityCoverageState.Unknown));
            }
            else if (expectedGeometryType != actualGeometryType)
            {
                findings.Add(Finding(
                    MetadataCompatibilityCode.SpatialGeometryTypeMismatch,
                    MetadataCompatibilityFindingSeverity.Error,
                    MetadataCompatibilityFindingKind.Spatial,
                    source.Metadata.Id,
                    MetadataSemanticArtifactKind.Resource,
                    null,
                    source.Metadata.Title ?? source.Metadata.Name,
                    "The target resource geometry type does not match the proposed geometry type.",
                    Value("geometryType", expectedGeometryType.ToString()),
                    Value("geometryType", actualGeometryType.ToString()),
                    MetadataCompatibilityRequiredAction.UpdateSpatial,
                    MetadataCompatibilityCoverageState.Uncovered));
            }
        }

        var expectedSrid = source.ReadSrid();
        if (expectedSrid is not null)
        {
            var actualSrid = target.ReadSrid();
            if (actualSrid is null)
            {
                findings.Add(Finding(
                    MetadataCompatibilityCode.SpatialCrsMismatch,
                    MetadataCompatibilityFindingSeverity.Warning,
                    MetadataCompatibilityFindingKind.Spatial,
                    source.Metadata.Id,
                    MetadataSemanticArtifactKind.Resource,
                    null,
                    source.Metadata.Title ?? source.Metadata.Name,
                    "The target resource does not declare comparable CRS metadata.",
                    Value("srid", expectedSrid.Value.ToString(CultureInfo.InvariantCulture)),
                    Value("srid", "unavailable"),
                    MetadataCompatibilityRequiredAction.UpdateSpatial,
                    MetadataCompatibilityCoverageState.Unknown));
            }
            else if (expectedSrid.Value != actualSrid.Value)
            {
                findings.Add(Finding(
                    MetadataCompatibilityCode.SpatialCrsMismatch,
                    MetadataCompatibilityFindingSeverity.Error,
                    MetadataCompatibilityFindingKind.Spatial,
                    source.Metadata.Id,
                    MetadataSemanticArtifactKind.Resource,
                    null,
                    source.Metadata.Title ?? source.Metadata.Name,
                    "The target resource CRS/SRID does not match the proposed CRS/SRID.",
                    Value("srid", expectedSrid.Value.ToString(CultureInfo.InvariantCulture)),
                    Value("srid", actualSrid.Value.ToString(CultureInfo.InvariantCulture)),
                    MetadataCompatibilityRequiredAction.UpdateSpatial,
                    MetadataCompatibilityCoverageState.Uncovered));
            }
        }
    }

    private static void CompareTemporal(
        MetadataV2Object source,
        MetadataV2Object target,
        List<MetadataCompatibilityFinding> findings)
    {
        var expected = source.ReadTemporalFields();
        if (expected.StartTimeField is null && expected.EndTimeField is null && expected.TrackIdField is null)
        {
            return;
        }

        var actual = target.ReadTemporalFields();
        if (!string.Equals(expected.StartTimeField, actual.StartTimeField, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(expected.EndTimeField, actual.EndTimeField, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(expected.TrackIdField, actual.TrackIdField, StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.TemporalFieldMismatch,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Temporal,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target resource temporal field metadata does not match the proposed temporal field metadata.",
                Value("temporal", FormatTemporal(expected), TemporalDetails(expected)),
                Value("temporal", FormatTemporal(actual), TemporalDetails(actual)),
                MetadataCompatibilityRequiredAction.UpdateTemporal,
                MetadataCompatibilityCoverageState.Uncovered));
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;


public static partial class MetadataCompatibilityAnalyzer
{
    private static void CompareStorage(
        MetadataV2Object source,
        MetadataV2Object target,
        MetadataV2GraphSnapshot sourceSnapshot,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        var sourceBinding = ResolvePrimaryStorage(source, sourceSnapshot);
        if (sourceBinding is null)
        {
            return;
        }

        var targetBinding = ResolvePrimaryStorage(target, targetSnapshot);
        if (targetBinding is null)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.StorageBindingMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Storage,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target resource is missing a required primary storage binding.",
                Value(
                    "storageBinding",
                    source.PrimaryStorageBindingId ?? sourceBinding.Metadata.Id,
                    StorageDetails(sourceBinding)),
                Value("storageBinding", "missing"),
                MetadataCompatibilityRequiredAction.UpdateStorage,
                MetadataCompatibilityCoverageState.Uncovered));
            return;
        }

        if (sourceBinding.StorageType != targetBinding.StorageType)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.StorageTypeMismatch,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Storage,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target storage type does not match the proposed storage type.",
                Value("storageType", sourceBinding.StorageType.ToString()),
                Value("storageType", targetBinding.StorageType.ToString()),
                MetadataCompatibilityRequiredAction.UpdateStorage,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        foreach (var capability in sourceBinding.Capabilities.Where(capability => !targetBinding.Capabilities.Contains(capability)))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.StorageCapabilityMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Storage,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target storage binding is missing a required capability.",
                Value("capability", capability.ToString()),
                Value("capability", "missing"),
                MetadataCompatibilityRequiredAction.UpdateStorage,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        if (!string.Equals(sourceBinding.Locator, targetBinding.Locator, StringComparison.Ordinal))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.StorageLocatorChanged,
                MetadataCompatibilityFindingSeverity.Warning,
                MetadataCompatibilityFindingKind.Storage,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Resource,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target storage locator differs from the proposed storage locator.",
                Value("locator", SafeLocator(sourceBinding.Locator)),
                Value("locator", SafeLocator(targetBinding.Locator)),
                MetadataCompatibilityRequiredAction.ManualReview,
                MetadataCompatibilityCoverageState.NotApplicable));
        }
    }

    private static void CompareService(
        MetadataV2Service source,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        if (!targetSnapshot.Index.ServicesById.TryGetValue(source.Metadata.Id, out var target))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.ServiceMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Service,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Service,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target environment is missing a required service.",
                Value("serviceType", source.ServiceType.ToString(), ServiceDetails(source)),
                Value("service", "missing"),
                MetadataCompatibilityRequiredAction.AddService,
                MetadataCompatibilityCoverageState.Uncovered));
            return;
        }

        if (source.ServiceType != target.ServiceType)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.ServiceTypeMismatch,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Service,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Service,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target service type does not match the proposed service type.",
                Value("serviceType", source.ServiceType.ToString()),
                Value("serviceType", target.ServiceType.ToString()),
                MetadataCompatibilityRequiredAction.UpdateService,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        if (!string.Equals(source.Route, target.Route, StringComparison.Ordinal))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.ServiceRouteChanged,
                MetadataCompatibilityFindingSeverity.Warning,
                MetadataCompatibilityFindingKind.Service,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Service,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target service route differs from the proposed service route.",
                Value("route", source.Route),
                Value("route", target.Route),
                MetadataCompatibilityRequiredAction.UpdateService,
                MetadataCompatibilityCoverageState.NotApplicable));
        }

        foreach (var protocol in (source.EnabledProtocols ?? Array.Empty<string>())
            .Where(protocol => target.EnabledProtocols is null ||
                !target.EnabledProtocols.Contains(protocol, StringComparer.OrdinalIgnoreCase)))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.ServiceProtocolMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Service,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Service,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target service is missing a required enabled protocol.",
                Value("protocol", protocol),
                Value("protocol", "missing"),
                MetadataCompatibilityRequiredAction.UpdateService,
                MetadataCompatibilityCoverageState.Uncovered));
        }
    }

    private static void ComparePublication(
        MetadataV2Layer source,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        if (!targetSnapshot.Index.PublicationsById.TryGetValue(source.Metadata.Id, out var target))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.PublicationMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Publication,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Publication,
                source.ResourceId,
                source.TitleOverride ?? source.Metadata.Title ?? source.Metadata.Name,
                "The target environment is missing a required publication.",
                Value("publicationType", source.PublicationType.ToString(), PublicationDetails(source)),
                Value("publication", "missing"),
                MetadataCompatibilityRequiredAction.AddPublication,
                MetadataCompatibilityCoverageState.Uncovered));
            return;
        }

        if (source.PublicationType != target.PublicationType)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.PublicationTypeMismatch,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Publication,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Publication,
                source.ResourceId,
                source.TitleOverride ?? source.Metadata.Title ?? source.Metadata.Name,
                "The target publication type does not match the proposed publication type.",
                Value("publicationType", source.PublicationType.ToString(), PublicationDetails(source)),
                Value("publicationType", target.PublicationType.ToString(), PublicationDetails(target)),
                MetadataCompatibilityRequiredAction.UpdatePublication,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        if (!string.Equals(source.ResourceId, target.ResourceId, StringComparison.Ordinal) ||
            !string.Equals(source.ServiceId, target.ServiceId, StringComparison.Ordinal) ||
            !string.Equals(source.Path, target.Path, StringComparison.Ordinal) ||
            !string.Equals(source.ServiceLocalId, target.ServiceLocalId, StringComparison.Ordinal) ||
            source.LayerIndex != target.LayerIndex)
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.PublicationRouteChanged,
                MetadataCompatibilityFindingSeverity.Warning,
                MetadataCompatibilityFindingKind.Publication,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Publication,
                source.ResourceId,
                source.TitleOverride ?? source.Metadata.Title ?? source.Metadata.Name,
                "The target publication resource, service, route, path, layer index, or local id differs from the proposed publication.",
                Value("publicationRoute", FormatPublicationRoute(source), PublicationDetails(source)),
                Value("publicationRoute", FormatPublicationRoute(target), PublicationDetails(target)),
                MetadataCompatibilityRequiredAction.UpdatePublication,
                MetadataCompatibilityCoverageState.NotApplicable));
        }

        foreach (var format in source.SupportedFormats.Where(format => !target.SupportedFormats.Contains(format, StringComparer.OrdinalIgnoreCase)))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.PublicationFormatMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Publication,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Publication,
                source.ResourceId,
                source.TitleOverride ?? source.Metadata.Title ?? source.Metadata.Name,
                "The target publication is missing a required supported format.",
                Value("format", format),
                Value("format", "missing"),
                MetadataCompatibilityRequiredAction.UpdatePublication,
                MetadataCompatibilityCoverageState.Uncovered));
        }

        foreach (var capability in source.Capabilities.Where(capability => !target.Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase)))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.PublicationCapabilityMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Publication,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Publication,
                source.ResourceId,
                source.TitleOverride ?? source.Metadata.Title ?? source.Metadata.Name,
                "The target publication is missing a required capability.",
                Value("capability", capability),
                Value("capability", "missing"),
                MetadataCompatibilityRequiredAction.UpdatePublication,
                MetadataCompatibilityCoverageState.Uncovered));
        }
    }

    private static void CompareCatalog(
        MetadataV2Catalog source,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        if (targetSnapshot.Index.CatalogsById.ContainsKey(source.Metadata.Id))
        {
            return;
        }

        findings.Add(Finding(
            MetadataCompatibilityCode.ResourceMissing,
            MetadataCompatibilityFindingSeverity.Error,
            MetadataCompatibilityFindingKind.Resource,
            source.Metadata.Id,
            MetadataSemanticArtifactKind.Catalog,
            null,
            source.Metadata.Title ?? source.Metadata.Name,
            "The target environment is missing a required catalog.",
            Value("catalog", source.Target),
            Value("catalog", "missing"),
            MetadataCompatibilityRequiredAction.AddResource,
            MetadataCompatibilityCoverageState.Uncovered));
    }

    private static void ComparePolicy(
        MetadataV2Policy source,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        if (targetSnapshot.Index.PoliciesById.ContainsKey(source.Metadata.Id))
        {
            return;
        }

        findings.Add(Finding(
            MetadataCompatibilityCode.PolicyReferenceMissing,
            MetadataCompatibilityFindingSeverity.Error,
            MetadataCompatibilityFindingKind.Policy,
            source.Metadata.Id,
            MetadataSemanticArtifactKind.Policy,
            null,
            source.Metadata.Title ?? source.Metadata.Name,
            "The target environment is missing a required policy.",
            Value("policy", source.Metadata.Id),
            Value("policy", "missing"),
            MetadataCompatibilityRequiredAction.ManualReview,
            MetadataCompatibilityCoverageState.Uncovered));
    }

    private static void CompareRole(
        MetadataV2Role source,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        if (!targetSnapshot.Index.RolesById.TryGetValue(source.Metadata.Id, out var target))
        {
            findings.Add(Finding(
                MetadataCompatibilityCode.PolicyReferenceMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Policy,
                source.Metadata.Id,
                MetadataSemanticArtifactKind.Role,
                null,
                source.Metadata.Title ?? source.Metadata.Name,
                "The target environment is missing a required role.",
                Value("role", source.Metadata.Id),
                Value("role", "missing"),
                MetadataCompatibilityRequiredAction.ManualReview,
                MetadataCompatibilityCoverageState.Uncovered));
            return;
        }

        ComparePolicyReferences(source.Metadata.Id, MetadataSemanticArtifactKind.Role, source.PolicyIds, target.PolicyIds, targetSnapshot, findings);
    }

    private static void ComparePolicyReferences(
        string semanticId,
        MetadataSemanticArtifactKind semanticKind,
        IReadOnlyList<string> expectedPolicyIds,
        IReadOnlyList<string> actualPolicyIds,
        MetadataV2GraphSnapshot targetSnapshot,
        List<MetadataCompatibilityFinding> findings)
    {
        foreach (var policyId in expectedPolicyIds)
        {
            if (actualPolicyIds.Contains(policyId, StringComparer.Ordinal) &&
                targetSnapshot.Index.PoliciesById.ContainsKey(policyId))
            {
                continue;
            }

            findings.Add(Finding(
                MetadataCompatibilityCode.PolicyReferenceMissing,
                MetadataCompatibilityFindingSeverity.Error,
                MetadataCompatibilityFindingKind.Policy,
                semanticId,
                semanticKind,
                null,
                semanticId,
                "The target environment is missing a required policy reference.",
                Value("policy", policyId),
                Value("policy", "missing"),
                MetadataCompatibilityRequiredAction.ManualReview,
                MetadataCompatibilityCoverageState.Uncovered));
        }
    }
}

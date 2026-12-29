// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Core.Features.Migration.Services;

public static partial class MigrationManifestTranslator
{
    private static void AddReviewItems(
        string sourceKind,
        string sourceId,
        string kind,
        MigrationCompatibilityAssessment compatibility,
        List<MigrationManifestReviewItem> manualReviewItems,
        List<MigrationManifestReviewItem> unsupportedItems)
    {
        if (IsCompatible(compatibility.Level))
        {
            return;
        }

        var reviewItem = new MigrationManifestReviewItem
        {
            SourceId = sourceId,
            Kind = kind,
            Code = compatibility.Code ?? BuildFallbackCode(sourceKind, kind, compatibility.Level),
            Severity = IsIncompatible(compatibility.Level) ? "unsupported" : "manual-review",
            Reason = compatibility.Reason,
            ManualSteps = Order(compatibility.ManualSteps),
            Warnings = Order(compatibility.Warnings)
        };

        if (IsIncompatible(compatibility.Level))
        {
            unsupportedItems.Add(reviewItem);
        }
        else
        {
            manualReviewItems.Add(reviewItem);
        }
    }

    private static MigrationManifestServicePlan[] BuildServicePlans(
        MigrationSourceInventoryArtifact inventory,
        string targetServiceName,
        MigrationManifestServiceIdentity serviceIdentity)
    {
        if (!IsOgcRenderOnlySource(inventory.SourceKind))
        {
            return [];
        }

        var serviceType = GetSourceProtocol(inventory);
        return inventory.Containers
            .OrderBy(static container => container.Id, StringComparer.Ordinal)
            .Select(container =>
            {
                var resources = inventory.Resources
                    .Where(resource => string.Equals(resource.ContainerId, container.Id, StringComparison.Ordinal));
                var styles = inventory.Styles
                    .Where(style => string.Equals(style.ContainerId, container.Id, StringComparison.Ordinal));
                var dependencies = inventory.ExternalDependencies
                    .Where(dependency => string.Equals(dependency.ContainerId, container.Id, StringComparison.Ordinal));

                var planResult = BuildRenderPlanResult(inventory, container.Id);

                return new MigrationManifestServicePlan
                {
                    SourceContainerId = container.Id,
                    SourceKind = container.Kind,
                    Action = "manual-review",
                    TargetServiceName = targetServiceName,
                    ServiceType = serviceType,
                    ResourceIds = Order(resources.Select(static resource => resource.Id)),
                    StyleIds = Order(styles.Select(static style => style.Id)),
                    ExternalDependencyIds = Order(dependencies.Select(static dependency => dependency.Id)),
                    PlanEntries = planResult.Entries,
                    Diagnostics = planResult.Diagnostics,
                    Identity = serviceIdentity with
                    {
                        SourceServiceId = serviceIdentity.SourceServiceId ?? container.Id
                    },
                    Compatibility = container.Compatibility
                };
            })
            .ToArray();
    }

    private static OgcRenderMigrationPlanResult BuildRenderPlanResult(
        MigrationSourceInventoryArtifact inventory,
        string containerId)
    {
        if (OgcWmsMigrationPlanner.CanPlan(inventory))
        {
            return OgcWmsMigrationPlanner.Plan(inventory, containerId);
        }

        if (OgcWmtsMigrationPlanner.CanPlan(inventory))
        {
            return OgcWmtsMigrationPlanner.Plan(inventory, containerId);
        }

        return OgcRenderMigrationPlanResult.Empty;
    }

    // Attachments at or below this size are small enough for the automated migration lane.
    // Above this size we capture the metadata but require an operator-supervised follow-up so the
    // automated lane is not blocked by large binary transfers.
    private const long AttachmentAutomatedSizeLimitBytes = 10L * 1024L * 1024L; // 10 MiB

    // Attachments above this size are escalated past assisted to manual review because they need
    // out-of-band transfer planning (network, object storage, etc.) rather than inline migration.
    private const long AttachmentManualReviewSizeLimitBytes = 100L * 1024L * 1024L; // 100 MiB

    private static readonly HashSet<string> SupportedAttachmentContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/gif",
        "image/webp",
        "application/pdf",
        "text/plain",
        "text/csv",
        "application/json"
    };

    private static MigrationManifestAttachmentRecord[] BuildResourceAttachments(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource,
        string targetServiceName,
        string targetResourceName)
    {
        if (!MigrationSourceKinds.IsGeoServicesRest(inventory.SourceKind))
        {
            return [];
        }

        var dependencyIdSet = new HashSet<string>(resource.ExternalDependencyIds, StringComparer.Ordinal);
        var records = new List<MigrationManifestAttachmentRecord>();

        foreach (var dependency in inventory.ExternalDependencies
                     .Where(d => string.Equals(d.Kind, "attachments", StringComparison.OrdinalIgnoreCase))
                     .Where(d => string.Equals(d.ResourceId, resource.Id, StringComparison.Ordinal) ||
                                 dependencyIdSet.Contains(d.Id))
                     .OrderBy(static d => d.Id, StringComparer.Ordinal))
        {
            var attachmentId = dependency.Metadata.TryGetValue("attachmentId", out var advertisedId) &&
                               !string.IsNullOrWhiteSpace(advertisedId)
                ? advertisedId
                : dependency.Id;
            var name = dependency.Metadata.TryGetValue("name", out var advertisedName) &&
                       !string.IsNullOrWhiteSpace(advertisedName)
                ? advertisedName
                : dependency.Name;
            var contentType = dependency.Metadata.TryGetValue("contentType", out var ct) && !string.IsNullOrWhiteSpace(ct)
                ? ct
                : null;
            long? size = null;
            if (dependency.Metadata.TryGetValue("size", out var sizeText) &&
                long.TryParse(sizeText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedSize) &&
                parsedSize >= 0)
            {
                size = parsedSize;
            }

            var (classification, reason) = ClassifyAttachment(size, contentType);
            string? targetRef = classification switch
            {
                MigrationManifestAttachmentClassifications.Automated or
                    MigrationManifestAttachmentClassifications.Assisted =>
                    $"target:attachment:{targetServiceName}:{targetResourceName}:{attachmentId}",
                _ => null
            };

            records.Add(new MigrationManifestAttachmentRecord
            {
                SourceAttachmentId = attachmentId,
                SourceResourceId = resource.Id,
                Name = string.IsNullOrWhiteSpace(name) ? null : name,
                ContentType = contentType,
                Size = size,
                Classification = classification,
                TargetAttachmentRef = targetRef,
                Reason = reason
            });
        }

        return records
            .OrderBy(static r => r.SourceAttachmentId, StringComparer.Ordinal)
            .ToArray();
    }

    private static (string Classification, string? Reason) ClassifyAttachment(long? size, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType) && !SupportedAttachmentContentTypes.Contains(contentType))
        {
            return (
                MigrationManifestAttachmentClassifications.ManualReview,
                $"Attachment content type '{contentType}' is outside the supported automated allowlist; capture for operator review.");
        }

        if (size is null)
        {
            return (
                MigrationManifestAttachmentClassifications.ManualReview,
                "Attachment size was not advertised by the source; defer to operator review before migration.");
        }

        if (size.Value <= AttachmentAutomatedSizeLimitBytes)
        {
            return (MigrationManifestAttachmentClassifications.Automated, null);
        }

        if (size.Value <= AttachmentManualReviewSizeLimitBytes)
        {
            return (
                MigrationManifestAttachmentClassifications.Assisted,
                $"Attachment exceeds the {AttachmentAutomatedSizeLimitBytes / (1024L * 1024L)} MiB automated lane and will run through the assisted attachment migration step.");
        }

        return (
            MigrationManifestAttachmentClassifications.ManualReview,
            $"Attachment exceeds the {AttachmentManualReviewSizeLimitBytes / (1024L * 1024L)} MiB assisted lane and must be planned out-of-band by an operator.");
    }

    private static MigrationManifestRelationshipRecord[] BuildResourceRelationships(
        MigrationSourceInventoryArtifact inventory,
        MigrationInventoryResource resource,
        string targetServiceName,
        string targetResourceName)
    {
        if (!MigrationSourceKinds.IsGeoServicesRest(inventory.SourceKind))
        {
            return [];
        }

        var records = new List<MigrationManifestRelationshipRecord>();

        foreach (var classification in inventory.FidelityClassifications
                     .Where(c => string.Equals(c.SourceId, resource.Id, StringComparison.Ordinal))
                     .Where(c => string.Equals(c.Category, "relationships", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(static c => c.Id, StringComparer.Ordinal))
        {
            var relationshipId = classification.Metadata.TryGetValue("relationshipId", out var advertisedId) &&
                                 !string.IsNullOrWhiteSpace(advertisedId)
                ? advertisedId
                : classification.Id;
            var name = classification.Metadata.TryGetValue("name", out var advertisedName) &&
                       !string.IsNullOrWhiteSpace(advertisedName)
                ? advertisedName
                : classification.Name;
            var cardinality = classification.Metadata.TryGetValue("cardinality", out var card) &&
                              !string.IsNullOrWhiteSpace(card)
                ? card
                : null;
            var relationshipType = classification.Metadata.TryGetValue("relationshipType", out var rt) &&
                                   !string.IsNullOrWhiteSpace(rt)
                ? rt
                : null;
            var role = classification.Metadata.TryGetValue("role", out var roleValue) &&
                       !string.IsNullOrWhiteSpace(roleValue)
                ? roleValue
                : null;
            var originKeyField = classification.Metadata.TryGetValue("originKeyField", out var okf) &&
                                 !string.IsNullOrWhiteSpace(okf)
                ? okf
                : null;
            var destinationKeyField = classification.Metadata.TryGetValue("destinationKeyField", out var dkf) &&
                                      !string.IsNullOrWhiteSpace(dkf)
                ? dkf
                : null;
            int? geoServicesRelationshipId = null;
            if (classification.Metadata.TryGetValue("relationshipId", out var geoServicesRelationshipIdText) &&
                int.TryParse(geoServicesRelationshipIdText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedGeoServicesRelationshipId))
            {
                geoServicesRelationshipId = parsedGeoServicesRelationshipId;
            }
            var relatedLayerIds = ExtractRelatedLayerIds(classification);

            var (cls, reason) = ClassifyRelationship(cardinality, relationshipType, relatedLayerIds);
            string? targetRef = cls switch
            {
                MigrationManifestRelationshipClassifications.Automated or
                    MigrationManifestRelationshipClassifications.Assisted =>
                    $"target:relationship:{targetServiceName}:{targetResourceName}:{relationshipId}",
                _ => null
            };

            records.Add(new MigrationManifestRelationshipRecord
            {
                SourceRelationshipId = relationshipId,
                SourceResourceId = resource.Id,
                Name = string.IsNullOrWhiteSpace(name) ? null : name,
                Cardinality = cardinality,
                RelationshipType = relationshipType,
                RelatedLayerIds = relatedLayerIds,
                Role = role,
                OriginKeyField = originKeyField,
                DestinationKeyField = destinationKeyField,
                GeoServicesRelationshipId = geoServicesRelationshipId,
                Classification = cls,
                TargetRelationshipRef = targetRef,
                Reason = reason
            });
        }

        return records
            .OrderBy(static r => r.SourceRelationshipId, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] ExtractRelatedLayerIds(MigrationFidelityClassificationRecord classification)
    {
        if (classification.Metadata.TryGetValue("relatedLayerIds", out var csv) && !string.IsNullOrWhiteSpace(csv))
        {
            return Order(csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return Order(classification.RelatedIds);
    }

    private static (string Classification, string? Reason) ClassifyRelationship(
        string? cardinality,
        string? relationshipType,
        string[] relatedLayerIds)
    {
        if (!string.IsNullOrWhiteSpace(relationshipType) &&
            (relationshipType.Equals("composite", StringComparison.OrdinalIgnoreCase) ||
             relationshipType.Equals("attributed", StringComparison.OrdinalIgnoreCase)))
        {
            return (
                MigrationManifestRelationshipClassifications.ManualReview,
                $"Relationship type '{relationshipType}' carries side-effects (composite delete or junction attributes) that this slice does not recreate automatically.");
        }

        if (relatedLayerIds.Length == 0)
        {
            return (
                MigrationManifestRelationshipClassifications.ManualReview,
                "Relationship did not advertise related layer ids; operator must identify and re-link related layers before cutover.");
        }

        var normalizedCardinality = NormalizeCardinality(cardinality);
        return normalizedCardinality switch
        {
            "1:1" or "1:N" => (
                MigrationManifestRelationshipClassifications.Assisted,
                $"Relationship cardinality '{normalizedCardinality}' captured; target apply recreates the foreign key during the assisted relationship step."),
            "M:N" => (
                MigrationManifestRelationshipClassifications.ManualReview,
                "Relationship cardinality 'M:N' requires a junction table that automated apply does not recreate; operator review required."),
            _ => (
                MigrationManifestRelationshipClassifications.ManualReview,
                string.IsNullOrWhiteSpace(cardinality)
                    ? "Relationship cardinality was not advertised; operator must confirm cardinality before recreating the link."
                    : $"Relationship cardinality '{cardinality}' is not recognized by the automated lane; operator review required.")
        };
    }
}

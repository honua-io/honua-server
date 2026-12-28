// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Services;

public sealed partial class MetadataReleaseService
{
    private static MetadataSemanticInventoryEntry ToInventoryEntry(MetadataV2Object resource)
        => new()
        {
            SemanticId = resource.Metadata.Id,
            ArtifactKind = MetadataSemanticArtifactKind.Resource,
            ResourceType = resource.Type,
            Name = resource.Metadata.Name,
            Namespace = resource.Metadata.Namespace,
            Title = resource.Metadata.Title,
            MetadataGeneration = resource.Metadata.Generation,
            Status = resource.Status,
            ContentVersionId = ExtractContentVersion(resource.Metadata),
            Provenance = ExtractProvenance(resource.Metadata),
            PolicyIds = resource.PolicyIds,
        };

    private static MetadataSemanticInventoryEntry ToInventoryEntry(MetadataV2Object resource, MetadataV2Field field)
        => new()
        {
            SemanticId = GetFieldSemanticId(resource, field),
            ArtifactKind = MetadataSemanticArtifactKind.Field,
            ResourceType = resource.Type,
            ParentSemanticId = resource.Metadata.Id,
            Name = field.Name,
            Namespace = resource.Metadata.Namespace,
            Title = field.Title,
            MetadataGeneration = resource.Metadata.Generation,
            ContentVersionId = ExtractContentVersion(resource.Metadata),
            Provenance = ExtractProvenance(resource.Metadata),
            PolicyIds = resource.PolicyIds,
        };

    private static MetadataSemanticInventoryEntry ToInventoryEntry(MetadataV2Service service)
        => new()
        {
            SemanticId = service.Metadata.Id,
            ArtifactKind = MetadataSemanticArtifactKind.Service,
            ServiceType = service.ServiceType,
            Name = service.Metadata.Name,
            Namespace = service.Metadata.Namespace,
            Title = service.Metadata.Title,
            MetadataGeneration = service.Metadata.Generation,
            Status = service.Status,
            ContentVersionId = ExtractContentVersion(service.Metadata),
            Provenance = ExtractProvenance(service.Metadata),
        };

    private static MetadataSemanticInventoryEntry ToInventoryEntry(
        MetadataV2Layer publication,
        MetadataV2Object? resource)
        => new()
        {
            SemanticId = publication.Metadata.Id,
            ArtifactKind = MetadataSemanticArtifactKind.Publication,
            ResourceType = resource?.Type,
            PublicationType = publication.PublicationType,
            ParentSemanticId = publication.ResourceId,
            Name = publication.Metadata.Name,
            Namespace = publication.Metadata.Namespace,
            Title = publication.TitleOverride ?? publication.Metadata.Title,
            MetadataGeneration = publication.Metadata.Generation,
            Status = publication.Status,
            ContentVersionId = ExtractContentVersion(publication.Metadata),
            Provenance = ExtractProvenance(publication.Metadata),
        };

    private static MetadataSemanticInventoryEntry ToInventoryEntry(MetadataV2Catalog catalog)
        => new()
        {
            SemanticId = catalog.Metadata.Id,
            ArtifactKind = MetadataSemanticArtifactKind.Catalog,
            Name = catalog.Metadata.Name,
            Namespace = catalog.Metadata.Namespace,
            Title = catalog.Metadata.Title,
            MetadataGeneration = catalog.Metadata.Generation,
            Status = catalog.Status,
            ContentVersionId = ExtractContentVersion(catalog.Metadata),
            Provenance = ExtractProvenance(catalog.Metadata),
        };

    private static MetadataSemanticInventoryEntry ToInventoryEntry(MetadataV2Policy policy)
        => new()
        {
            SemanticId = policy.Metadata.Id,
            ArtifactKind = MetadataSemanticArtifactKind.Policy,
            Name = policy.Metadata.Name,
            Namespace = policy.Metadata.Namespace,
            Title = policy.Metadata.Title,
            MetadataGeneration = policy.Metadata.Generation,
            Status = policy.Status,
            ContentVersionId = ExtractContentVersion(policy.Metadata),
            Provenance = ExtractProvenance(policy.Metadata),
        };

    private static MetadataSemanticInventoryEntry ToInventoryEntry(MetadataV2Role role)
        => new()
        {
            SemanticId = role.Metadata.Id,
            ArtifactKind = MetadataSemanticArtifactKind.Role,
            Name = role.Metadata.Name,
            Namespace = role.Metadata.Namespace,
            Title = role.Metadata.Title,
            MetadataGeneration = role.Metadata.Generation,
            Status = role.Status,
            ContentVersionId = ExtractContentVersion(role.Metadata),
            Provenance = ExtractProvenance(role.Metadata),
            PolicyIds = role.PolicyIds,
        };

    private static MetadataBoundResourceSummary ToResourceSummary(MetadataV2Object resource)
        => new()
        {
            Id = resource.Metadata.Id,
            Name = resource.Metadata.Name,
            Namespace = resource.Metadata.Namespace,
            Title = resource.Metadata.Title,
            ResourceType = resource.Type,
            PrimaryStorageBindingId = resource.PrimaryStorageBindingId,
        };

    private static MetadataBoundFieldSummary ToFieldSummary(MetadataV2Object resource, MetadataV2Field field)
        => new()
        {
            SemanticId = GetFieldSemanticId(resource, field),
            ParentResourceId = resource.Metadata.Id,
            FieldName = field.Name,
            FieldType = field.Type.ToString().ToLowerInvariant(),
        };

    private static MetadataBoundFieldSummary? ToSourceFieldSummary(ResolvedSemanticArtifact artifact)
        => artifact.Field is not null && artifact.ParentResource is not null
            ? ToFieldSummary(artifact.ParentResource, artifact.Field)
            : null;

    private static MetadataBoundServiceSummary ToServiceSummary(MetadataV2Service service)
        => new()
        {
            Id = service.Metadata.Id,
            Name = service.Metadata.Name,
            Namespace = service.Metadata.Namespace,
            Title = service.Metadata.Title,
            ServiceType = service.ServiceType,
            Route = service.Route,
        };

    private static MetadataBoundPublicationSummary ToPublicationSummary(MetadataV2Layer publication)
        => new()
        {
            Id = publication.Metadata.Id,
            ResourceId = publication.ResourceId,
            ServiceId = publication.ServiceId,
            PublicationType = publication.PublicationType,
            Path = publication.Path,
            LayerIndex = publication.LayerIndex,
            ServiceLocalId = publication.ServiceLocalId,
        };

    private static MetadataBoundStorageSummary ToStorageSummary(MetadataV2StorageBinding storage)
        => new()
        {
            Id = storage.Metadata.Id,
            ResourceId = storage.ResourceId,
            StorageType = storage.StorageType,
            Locator = storage.Locator,
            ConnectionId = storage.ConnectionId,
        };

    private static MetadataBoundConnectionSummary ToConnectionSummary(MetadataV2Connection connection)
        => new()
        {
            Id = connection.Metadata.Id,
            Name = connection.Metadata.Name,
            ConnectionType = connection.Type,
            Provider = connection.Provider,
            Endpoint = connection.Endpoint,
            SecretRef = connection.SecretRef,
        };

    private static string? ExtractContentVersion(MetadataV2ObjectMetadata metadata)
    {
        if (TryGetString(metadata.Annotations, ContentVersionAnnotation, out var annotationValue) ||
            TryGetString(metadata.Annotations, ContentVersionCamelAnnotation, out annotationValue) ||
            TryGetString(metadata.Labels, ContentVersionAnnotation, out annotationValue) ||
            TryGetString(metadata.Labels, ContentVersionCamelAnnotation, out annotationValue))
        {
            return annotationValue;
        }

        return null;
    }

    private static ConsoleProvenanceRef[] ExtractProvenance(MetadataV2ObjectMetadata metadata)
    {
        if (!TryGetString(metadata.Annotations, ProvenanceAnnotation, out var value))
        {
            return Array.Empty<ConsoleProvenanceRef>();
        }

        return
        [
            new ConsoleProvenanceRef
            {
                Kind = "metadata-v2",
                ItemId = value,
                Rel = "derived-from",
                Namespace = metadata.Namespace,
            },
        ];
    }

    private static bool TryGetString(
        IReadOnlyDictionary<string, string> values,
        string key,
        out string value)
    {
        if (values.TryGetValue(key, out var candidate) && !string.IsNullOrWhiteSpace(candidate))
        {
            value = candidate.Trim();
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static string GetFieldSemanticId(MetadataV2Object resource, MetadataV2Field field)
        => string.IsNullOrWhiteSpace(field.SemanticId)
            ? $"field.{resource.Metadata.Id}.{field.Name}"
            : field.SemanticId.Trim();
}

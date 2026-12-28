// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Services;

public sealed partial class MetadataReleaseService
{
    private static List<MetadataSemanticInventoryEntry> ProjectInventory(
        MetadataV2GraphSnapshot snapshot,
        MetadataSemanticInventoryFilter filter)
    {
        var entries = new List<MetadataSemanticInventoryEntry>(
            snapshot.Graph.Resources.Count
            + snapshot.Graph.Services.Count
            + snapshot.Graph.Publications.Count
            + snapshot.Graph.Catalogs.Count
            + snapshot.Graph.Policies.Count
            + snapshot.Graph.Roles.Count);

        foreach (var resource in snapshot.Graph.Resources)
        {
            AddIfMatches(entries, ToInventoryEntry(resource), filter);
            foreach (var field in resource.SchemaFields)
            {
                AddIfMatches(entries, ToInventoryEntry(resource, field), filter);
            }
        }

        foreach (var service in snapshot.Graph.Services)
        {
            AddIfMatches(entries, ToInventoryEntry(service), filter);
        }

        foreach (var publication in snapshot.Graph.Publications)
        {
            snapshot.Index.ResourcesById.TryGetValue(publication.ResourceId, out var resource);
            AddIfMatches(entries, ToInventoryEntry(publication, resource), filter);
        }

        foreach (var catalog in snapshot.Graph.Catalogs)
        {
            AddIfMatches(entries, ToInventoryEntry(catalog), filter);
        }

        foreach (var policy in snapshot.Graph.Policies)
        {
            AddIfMatches(entries, ToInventoryEntry(policy), filter);
        }

        foreach (var role in snapshot.Graph.Roles)
        {
            AddIfMatches(entries, ToInventoryEntry(role), filter);
        }

        return entries;
    }

    private static void AddIfMatches(
        List<MetadataSemanticInventoryEntry> entries,
        MetadataSemanticInventoryEntry entry,
        MetadataSemanticInventoryFilter filter)
    {
        if (filter.ArtifactKind is { } artifactKind && entry.ArtifactKind != artifactKind)
        {
            return;
        }

        if (filter.ResourceType is { } resourceType && entry.ResourceType != resourceType)
        {
            return;
        }

        entries.Add(entry);
    }

    private static MetadataEnvironmentBindingSummary ProjectBinding(
        MetadataV2GraphSnapshot snapshot,
        string semanticId)
    {
        var artifact = ResolveArtifact(snapshot, semanticId);
        if (artifact is null)
        {
            return new MetadataEnvironmentBindingSummary
            {
                SemanticId = semanticId,
                Environment = snapshot.Graph.Environment,
                State = MetadataEnvironmentBindingState.Missing,
                Revision = snapshot.Revision,
                ETag = snapshot.Etag,
                LastObservedAt = snapshot.LoadedAt,
            };
        }

        var storage = ResolveStorage(snapshot, artifact);
        var connection = ResolveConnection(snapshot, storage);
        return new MetadataEnvironmentBindingSummary
        {
            SemanticId = semanticId,
            Environment = snapshot.Graph.Environment,
            State = MetadataEnvironmentBindingState.Bound,
            Revision = snapshot.Revision,
            ETag = snapshot.Etag,
            ArtifactKind = artifact.Kind,
            Resource = artifact.Resource is not null ? ToResourceSummary(artifact.Resource) :
                artifact.ParentResource is not null ? ToResourceSummary(artifact.ParentResource) : null,
            Field = artifact.Field is not null && artifact.ParentResource is not null
                ? ToFieldSummary(artifact.ParentResource, artifact.Field)
                : null,
            Service = artifact.Service is not null ? ToServiceSummary(artifact.Service) : null,
            Publication = artifact.Publication is not null ? ToPublicationSummary(artifact.Publication) : null,
            Storage = storage is not null ? ToStorageSummary(storage) : null,
            Connection = connection is not null ? ToConnectionSummary(connection) : null,
            ContentVersionId = artifact.ContentVersionId,
            LastObservedAt = snapshot.LoadedAt,
        };
    }

    private static ResolvedSemanticArtifact? ResolveArtifact(MetadataV2GraphSnapshot snapshot, string semanticId)
    {
        if (snapshot.Index.ResourcesById.TryGetValue(semanticId, out var resource))
        {
            return new ResolvedSemanticArtifact(
                semanticId,
                MetadataSemanticArtifactKind.Resource,
                Resource: resource,
                ContentVersionId: ExtractContentVersion(resource.Metadata),
                ProvenanceRefs: ExtractProvenance(resource.Metadata));
        }

        if (snapshot.Index.ServicesById.TryGetValue(semanticId, out var service))
        {
            return new ResolvedSemanticArtifact(
                semanticId,
                MetadataSemanticArtifactKind.Service,
                Service: service,
                ContentVersionId: ExtractContentVersion(service.Metadata),
                ProvenanceRefs: ExtractProvenance(service.Metadata));
        }

        if (snapshot.Index.PublicationsById.TryGetValue(semanticId, out var publication))
        {
            snapshot.Index.ResourcesById.TryGetValue(publication.ResourceId, out var publicationResource);
            snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var publicationService);
            return new ResolvedSemanticArtifact(
                semanticId,
                MetadataSemanticArtifactKind.Publication,
                ParentResource: publicationResource,
                Service: publicationService,
                Publication: publication,
                ContentVersionId: ExtractContentVersion(publication.Metadata),
                ProvenanceRefs: ExtractProvenance(publication.Metadata));
        }

        if (snapshot.Index.CatalogsById.TryGetValue(semanticId, out var catalog))
        {
            return new ResolvedSemanticArtifact(
                semanticId,
                MetadataSemanticArtifactKind.Catalog,
                Catalog: catalog,
                ContentVersionId: ExtractContentVersion(catalog.Metadata),
                ProvenanceRefs: ExtractProvenance(catalog.Metadata));
        }

        if (snapshot.Index.PoliciesById.TryGetValue(semanticId, out var policy))
        {
            return new ResolvedSemanticArtifact(
                semanticId,
                MetadataSemanticArtifactKind.Policy,
                Policy: policy,
                ContentVersionId: ExtractContentVersion(policy.Metadata),
                ProvenanceRefs: ExtractProvenance(policy.Metadata));
        }

        if (snapshot.Index.RolesById.TryGetValue(semanticId, out var role))
        {
            return new ResolvedSemanticArtifact(
                semanticId,
                MetadataSemanticArtifactKind.Role,
                Role: role,
                ContentVersionId: ExtractContentVersion(role.Metadata),
                ProvenanceRefs: ExtractProvenance(role.Metadata));
        }

        foreach (var candidateResource in snapshot.Graph.Resources)
        {
            foreach (var field in candidateResource.SchemaFields)
            {
                var fieldSemanticId = GetFieldSemanticId(candidateResource, field);
                if (!string.Equals(fieldSemanticId, semanticId, StringComparison.Ordinal))
                {
                    continue;
                }

                return new ResolvedSemanticArtifact(
                    semanticId,
                    MetadataSemanticArtifactKind.Field,
                    ParentResource: candidateResource,
                    Field: field,
                    ContentVersionId: ExtractContentVersion(candidateResource.Metadata),
                    ProvenanceRefs: ExtractProvenance(candidateResource.Metadata));
            }
        }

        return null;
    }

    private static MetadataV2StorageBinding? ResolveStorage(
        MetadataV2GraphSnapshot snapshot,
        ResolvedSemanticArtifact artifact)
    {
        var resource = artifact.Resource ?? artifact.ParentResource;
        if (artifact.Publication?.StorageBindingId is { Length: > 0 } publicationStorageBindingId &&
            snapshot.Index.StorageBindingsById.TryGetValue(publicationStorageBindingId, out var publicationStorage))
        {
            return publicationStorage;
        }

        if (resource?.PrimaryStorageBindingId is { Length: > 0 } primaryStorageBindingId &&
            snapshot.Index.StorageBindingsById.TryGetValue(primaryStorageBindingId, out var primaryStorage))
        {
            return primaryStorage;
        }

        if (resource is null)
        {
            return null;
        }

        return snapshot.Index.StorageBindingsByResource[resource.Metadata.Id].FirstOrDefault();
    }

    private static MetadataV2Connection? ResolveConnection(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2StorageBinding? storage)
    {
        if (storage?.ConnectionId is not { Length: > 0 } connectionId)
        {
            return null;
        }

        return snapshot.Index.ConnectionsById.TryGetValue(connectionId, out var connection) ? connection : null;
    }

    private static MetadataReleaseChangeClass ResolveChangeClass(
        CreateMetadataReleasePackageRequest request,
        string semanticId)
    {
        if (request.ChangeClasses is not null &&
            request.ChangeClasses.TryGetValue(semanticId, out var changeClass))
        {
            return changeClass;
        }

        return MetadataReleaseChangeClass.Metadata;
    }

    private static string[] ResolveDependencies(ResolvedSemanticArtifact artifact)
    {
        var dependencies = new List<string>(3);
        if (artifact.ParentResource is not null)
        {
            dependencies.Add(artifact.ParentResource.Metadata.Id);
        }

        if (artifact.Publication is not null)
        {
            dependencies.Add(artifact.Publication.ResourceId);
            dependencies.Add(artifact.Publication.ServiceId);
            if (!string.IsNullOrWhiteSpace(artifact.Publication.StorageBindingId))
            {
                dependencies.Add(artifact.Publication.StorageBindingId);
            }
        }

        return dependencies.Distinct(StringComparer.Ordinal).ToArray();
    }

    private sealed record ResolvedSemanticArtifact(
        string SemanticId,
        MetadataSemanticArtifactKind Kind,
        MetadataV2Object? Resource = null,
        MetadataV2Object? ParentResource = null,
        MetadataV2Field? Field = null,
        MetadataV2Service? Service = null,
        MetadataV2Layer? Publication = null,
        MetadataV2Catalog? Catalog = null,
        MetadataV2Policy? Policy = null,
        MetadataV2Role? Role = null,
        string? ContentVersionId = null,
        IReadOnlyList<ConsoleProvenanceRef>? ProvenanceRefs = null)
    {
        public IReadOnlyList<ConsoleProvenanceRef> Provenance { get; } =
            ProvenanceRefs ?? Array.Empty<ConsoleProvenanceRef>();
    }
}

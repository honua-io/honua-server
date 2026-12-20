// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Features.Admin;

internal sealed record DiscoveryMetadataTarget(
    MetadataV2ObjectMetadata Metadata,
    IReadOnlySet<string> ResourceIds,
    IReadOnlySet<string> ServiceIds,
    IReadOnlyList<DiscoveryPublicationImpact> Publications)
{
    public string ItemKind => ResourceIds.Count > 0 ? MetadataV2CustomFieldKinds.Dataset : MetadataV2CustomFieldKinds.Service;

    public string HistoryItemKind => ResourceIds.Count > 0 ? "resources" : "services";

    public static ResourceValidationResult<DiscoveryMetadataTarget> ForLayer(MetadataV2GraphSnapshot snapshot, int storageLayerId)
    {
        var resolution = snapshot.ResolveStorageResource(storageLayerId);
        if (resolution.IsAmbiguous)
            return ResourceValidationResult.AmbiguousIdentifier<DiscoveryMetadataTarget>(resolution.ConflictDetail!);
        var resource = resolution.Resource;
        if (resource is null)
            return ResourceValidationResult.NotFound<DiscoveryMetadataTarget>("Metadata target not found.");
        var resourceIds = new HashSet<string>(StringComparer.Ordinal) { resource.Metadata.Id };
        return ResourceValidationResult.Success(new DiscoveryMetadataTarget(
            resource.Metadata,
            resourceIds,
            new HashSet<string>(),
            Impact(snapshot, snapshot.Graph.Publications.Where(publication => resourceIds.Contains(publication.ResourceId)))));
    }

    public static ResourceValidationResult<DiscoveryMetadataTarget> ForService(MetadataV2GraphSnapshot snapshot, string serviceName)
    {
        var services = snapshot.Graph.Services.Where(service =>
            string.Equals(service.Metadata.Name, serviceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (services.Length == 0)
            return ResourceValidationResult.NotFound<DiscoveryMetadataTarget>("Metadata target not found.");
        var serviceIds = services.Select(service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal);
        return ResourceValidationResult.Success(new DiscoveryMetadataTarget(
            services[0].Metadata,
            new HashSet<string>(),
            serviceIds,
            Impact(snapshot, snapshot.Graph.Publications.Where(publication => serviceIds.Contains(publication.ServiceId)))));
    }

    public MetadataV2Graph Apply(MetadataV2Graph graph, DiscoveryMetadataUpdateRequest request, DateTimeOffset editedAt) => graph with
    {
        Resources = graph.Resources.Select(resource => ResourceIds.Contains(resource.Metadata.Id)
            ? resource with { Metadata = ApplyFields(resource.Metadata, request) with { UpdatedAt = editedAt } } : resource).ToArray(),
        Services = graph.Services.Select(service => ServiceIds.Contains(service.Metadata.Id)
            ? service with { Metadata = ApplyFields(service.Metadata, request) with { UpdatedAt = editedAt } } : service).ToArray(),
        Publications = FollowDatasetTitles(graph, request, editedAt),
        Revision = graph.Revision + 1
    };

    // A publication still carrying its dataset's title, or the dataset name publish gave it, has no title of its
    // own, so it follows the dataset's new title; a publication titled differently keeps its own.
    private MetadataV2Layer[] FollowDatasetTitles(MetadataV2Graph graph, DiscoveryMetadataUpdateRequest request,
        DateTimeOffset editedAt)
    {
        if (!request.TitleSpecified)
        {
            return graph.Publications.ToArray();
        }

        var datasets = graph.Resources
            .Where(resource => ResourceIds.Contains(resource.Metadata.Id))
            .DistinctBy(resource => resource.Metadata.Id, StringComparer.Ordinal)
            .ToDictionary(resource => resource.Metadata.Id, resource => resource.Metadata, StringComparer.Ordinal);
        return graph.Publications.Select(publication =>
            datasets.TryGetValue(publication.ResourceId, out var dataset) && CarriesDatasetTitle(publication.Metadata, dataset)
                ? publication with { Metadata = publication.Metadata with { Title = request.Title, UpdatedAt = editedAt } }
                : publication).ToArray();
    }

    private static bool CarriesDatasetTitle(MetadataV2ObjectMetadata publication, MetadataV2ObjectMetadata dataset)
        => NormalizeText(publication.Title) is { } title &&
           (string.Equals(title, NormalizeText(dataset.Title), StringComparison.Ordinal) ||
            string.Equals(title, NormalizeText(dataset.Name), StringComparison.Ordinal));

    public static MetadataV2ObjectMetadata ToNormalizedGovernanceCandidate(DiscoveryMetadataUpdateRequest request) => new()
    {
        License = request.License is null ? null : NormalizeLicense(request.License),
        Attribution = request.Attribution is null ? null : NormalizeText(request.Attribution),
        Publisher = request.Publisher is null ? null : NormalizeText(request.Publisher),
        Fees = request.Fees is null ? null : NormalizeText(request.Fees),
        AccessConstraints = request.AccessConstraints is null ? null : NormalizeText(request.AccessConstraints),
        ContactPoint = request.ContactPoint is null ? null : ApplyContactPoint(null, request.ContactPoint),
        Links = request.Links ?? [],
    };

    public static DiscoveryContactPoint? ToContactPointResponse(MetadataV2ContactPoint? contactPoint)
    {
        if (contactPoint is null)
            return null;
        var name = NormalizeText(contactPoint.Name);
        var email = NormalizeText(contactPoint.Email);
        var url = NormalizeText(contactPoint.Url);
        var phone = NormalizeText(contactPoint.Phone);
        return name is null && email is null && url is null && phone is null
            ? null
            : new DiscoveryContactPoint { Name = name, Email = email, Url = url, Phone = phone };
    }

    private static MetadataV2ObjectMetadata ApplyFields(MetadataV2ObjectMetadata metadata,
        DiscoveryMetadataUpdateRequest request) => metadata with
        {
            Title = request.TitleSpecified ? request.Title : metadata.Title,
            Description = request.DescriptionSpecified ? request.Description : metadata.Description,
            Keywords = request.KeywordsSpecified ? request.Keywords ?? [] : metadata.Keywords,
            Themes = request.HasThemes ? request.Themes! : metadata.Themes,
            Language = request.HasLanguage ? NormalizeText(request.Language) : metadata.Language,
            License = request.HasLicense
                ? (request.License is null ? null : NormalizeLicense(request.License))
                : metadata.License,
            Attribution = request.HasAttribution ? NormalizeText(request.Attribution) : metadata.Attribution,
            Publisher = request.HasPublisher ? NormalizeText(request.Publisher) : metadata.Publisher,
            Fees = request.HasFees ? NormalizeText(request.Fees) : metadata.Fees,
            AccessConstraints = request.HasAccessConstraints
                ? NormalizeText(request.AccessConstraints)
                : metadata.AccessConstraints,
            ContactPoint = request.HasContactPoint
                ? ApplyContactPoint(metadata.ContactPoint, request.ContactPoint)
                : metadata.ContactPoint,
            Links = request.HasLinks ? request.Links! : metadata.Links,
            CustomFields = request.CustomFields is null
                ? metadata.CustomFields
                : CloneCustomFields(request.CustomFields),
        };

    private static string? NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return value.Trim();
    }

    private static string? NormalizeLicense(string value)
    {
        var trimmed = NormalizeText(value);
        return trimmed is not null && string.Equals(trimmed, "proprietary", StringComparison.OrdinalIgnoreCase)
            ? "proprietary"
            : trimmed;
    }

    private static MetadataV2ContactPoint? ApplyContactPoint(
        MetadataV2ContactPoint? current,
        DiscoveryContactPoint? requested)
    {
        if (requested is null)
        {
            return current?.AdditionalProperties is { Count: > 0 }
                ? current with { Name = null, Email = null, Url = null, Phone = null }
                : null;
        }
        var name = NormalizeText(requested.Name);
        var email = NormalizeText(requested.Email);
        var url = NormalizeText(requested.Url);
        var phone = NormalizeText(requested.Phone);
        if (name is null && email is null && url is null && phone is null)
        {
            return current?.AdditionalProperties is { Count: > 0 }
                ? current with { Name = null, Email = null, Url = null, Phone = null }
                : null;
        }

        return (current ?? new MetadataV2ContactPoint()) with
        {
            Name = name,
            Email = email,
            Url = url,
            Phone = phone,
        };
    }

    private static Dictionary<string, JsonElement>? CloneCustomFields(IReadOnlyDictionary<string, JsonElement> fields)
    {
        var cloned = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in fields)
        {
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                cloned[key] = value.Clone();
            }
        }
        return cloned.Count == 0 ? null : cloned;
    }

    private static DiscoveryPublicationImpact[] Impact(MetadataV2GraphSnapshot snapshot,
        IEnumerable<MetadataV2Layer> publications) => publications.Select(publication => new DiscoveryPublicationImpact(
            publication.Metadata.Id, snapshot.Index.ServicesById[publication.ServiceId].Metadata.Name,
            ReadPublicationIdentifier(publication))
        {
            PreviewStorageLayerId = snapshot.IsRoutable(publication) ? snapshot.ResolveStorageLayerId(publication) : null
        }).ToArray();

    private static string ReadPublicationIdentifier(MetadataV2Layer publication)
    {
        var publicationWithIdentifier = publication.Identifier is null ? publication with { Identifier = new() } : publication;
        return publicationWithIdentifier.ServiceLocalId ?? publicationWithIdentifier.LayerIndex?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    }
}

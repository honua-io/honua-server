// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.Admin;

internal static class PublishedServiceOrganization
{
    // Short enough that the refusal, with a 64-character name, is never replaced by a generic message.
    private const string PublicNameRule =
        "use ASCII letters, digits, '_' and '-' (at most 64), and not a service type such as FeatureServer, or 'Utilities' outside a folder.";

    public const string ServiceAlreadyExistsMessage = "A service with this name already exists.";

    public static LayerPublishingException ServiceAlreadyExists()
        => new(LayerPublishingErrorKind.Conflict, ServiceAlreadyExistsMessage);

    public static void RequireNewService(MetadataV2Graph graph, string serviceName, LayerPublishRequest request)
    {
        if (request.RequireNewService && IsExistingService(graph, serviceName))
        {
            throw ServiceAlreadyExists();
        }
    }

    // Refuses a new service's public name before any rows are copied for it.
    public static void RequirePublicNameForNewService(MetadataV2Graph graph, string serviceName, LayerPublishRequest request)
    {
        if (!IsExistingService(graph, serviceName))
            RequirePublicName(request.PublicName ?? serviceName, request.FolderId.Value);
    }

    // Validation does not know the target folder, so it applies only the folder-independent part of the rule.
    public static string? NewServiceNameProblem(MetadataV2Graph graph, string serviceName, string? publicName)
    {
        var leaf = publicName ?? serviceName;
        return IsExistingService(graph, serviceName) || MetadataV2ServicePaths.IsPublicName(leaf, folderId: string.Empty)
            ? null
            : InvalidPublicNameMessage;
    }

    public static MetadataV2Service Apply(MetadataV2Graph graph, MetadataV2Service service, LayerPublishRequest request)
    {
        var existing = graph.Services.FirstOrDefault(s => string.Equals(s.Metadata.Name, service.Metadata.Name, StringComparison.OrdinalIgnoreCase));
        return existing is null ? Create(graph, service, request) : Preserve(existing, service, request);
    }

    private static MetadataV2Service Preserve(MetadataV2Service existing, MetadataV2Service service, LayerPublishRequest request)
    {
        if ((request.FolderId.IsSpecified && request.FolderId.Value != existing.FolderId) ||
            (request.PublicName is not null && request.PublicName != existing.EffectivePublicName))
            throw new LayerPublishingException(LayerPublishingErrorKind.Conflict,
                "Publishing cannot change service membership or public name. Use the service move operation for membership changes.");
        return service with { FolderId = existing.FolderId, PublicName = existing.PublicName };
    }

    private static MetadataV2ObjectMetadata PublicDisplayDefaults(MetadataV2ObjectMetadata metadata, string leaf)
        => metadata with
        {
            Title = metadata.Title is null || metadata.Title == metadata.Name ? leaf : metadata.Title,
            Description = metadata.Description is null || metadata.Description == $"Honua service '{metadata.Name}'"
                ? $"Honua service '{leaf}'" : metadata.Description
        };

    private static MetadataV2Service Create(MetadataV2Graph graph, MetadataV2Service service, LayerPublishRequest request)
    {
        var leaf = request.PublicName ?? service.Metadata.Name;
        RequirePublicName(leaf, request.FolderId.Value);
        var folderId = request.FolderId.Value;
        if (folderId is not null && !graph.Folders.Any(f => !f.Deleted && f.Metadata.Id == folderId &&
            MetadataV2ServicePaths.SameTenant(f.Metadata.Tenant, service.Metadata.Tenant)))
            throw new LayerPublishingException(LayerPublishingErrorKind.NotFound, "The folder must exist in the service tenant scope.");
        var published = service with
        {
            FolderId = folderId,
            PublicName = request.PublicName,
            Metadata = PublicDisplayDefaults(service.Metadata, leaf)
        };
        try
        {
            MetadataV2PathReservations.Reconcile(graph, graph with { Services = [.. graph.Services, published] });
        }
        catch (InvalidOperationException)
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Conflict, "The public service path is already reserved.");
        }
        return published;
    }

    private static bool IsExistingService(MetadataV2Graph graph, string serviceName)
        => graph.Services.Any(service => LayerPublicationScope.NamesService(service, serviceName));

    private static void RequirePublicName(string leaf, string? folderId)
    {
        if (!MetadataV2ServicePaths.IsPublicName(leaf, folderId))
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, InvalidPublicNameMessage);
    }

    // The rejected name is not echoed: the response sanitizer drops any message that contains certain words.
    private const string InvalidPublicNameMessage = $"This service name is not allowed: {PublicNameRule}";
}

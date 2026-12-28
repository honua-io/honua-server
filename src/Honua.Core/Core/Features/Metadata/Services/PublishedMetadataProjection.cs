// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Portal.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;

namespace Honua.Core.Features.Metadata.Services;

public sealed class PublishedMetadataProjection(
    IAccessPolicyEvaluator accessPolicyEvaluator,
    IPortalResourceReadAuthorizer readAuthorizer)
{
    private static readonly ClaimsPrincipal AnonymousPrincipal = new(new ClaimsIdentity());
    private static readonly ClaimsPrincipal AuthenticatedNoRolePrincipal =
        new(new ClaimsIdentity(authenticationType: "PortalAccessProbe"));

    public PublishedMetadataService? ProjectService(PublishedMetadataRequest request, MetadataV2Service service)
    {
        var snapshot = request.Snapshot;
        if (!service.IsRoutable() || !ReferenceEquals(service, snapshot.Index.ServicesById.GetValueOrDefault(service.Metadata.Id)))
        {
            return null;
        }

        var publications = snapshot.PublicationsForService(service.Metadata.Id);
        var visible = publications.Where(snapshot.IsAdvertisedAndRoutable)
            .Where(publication => ReferenceEquals(publication, snapshot.Index.PublicationsById[publication.Metadata.Id]))
            .Where(publication => readAuthorizer.Evaluate(
                request.Principal, snapshot.ResolveResource(publication), service, publication).IsAllowed)
            .ToArray();
        if (publications.Count > 0 && visible.Length == 0)
        {
            return null;
        }
        if (publications.Count == 0 && !readAuthorizer.Evaluate(request.Principal, null, service).IsAllowed)
        {
            return null;
        }

        var firstResource = visible.Length == 0 ? null : snapshot.ResolveResource(visible[0]);
        return new PublishedMetadataService
        {
            Service = service,
            Publications = visible,
            Access = DeriveAccessTier(firstResource?.AccessPolicy, service.AccessPolicy),
            FirstResource = firstResource,
            Url = ServiceUrl(request, service)
        };
    }

    public string DeriveAccessTier(AccessPolicy? layerPolicy, AccessPolicy? servicePolicy)
    {
        if (accessPolicyEvaluator.Evaluate(AnonymousPrincipal, layerPolicy, servicePolicy, scope: null).IsAllowed)
        {
            return PortalAccessLevels.Public;
        }
        return accessPolicyEvaluator.Evaluate(AuthenticatedNoRolePrincipal, layerPolicy, servicePolicy, scope: null).IsAllowed
            ? PortalAccessLevels.Org
            : PortalAccessLevels.Private;
    }

    public static string? ServiceUrl(PublishedMetadataRequest request, MetadataV2Service service)
    {
        var baseUrl = request.BaseUrl.TrimEnd('/');
        if (service.PrimaryProtocol is { } protocol && MetadataV2ServicePaths.ServiceTypes.Contains(protocol))
        {
            return $"{baseUrl}{MetadataV2ServicePaths.GeoServicesPath(request.Snapshot.Graph, service)}/{protocol}";
        }
        return service.Route is { Length: > 0 } route && route.StartsWith('/') && !route.StartsWith("//", StringComparison.Ordinal)
            ? baseUrl + route
            : null;
    }

    public static string? PublicationUrl(
        PublishedMetadataRequest request, MetadataV2Service service, MetadataV2Layer publication)
    {
        var serviceUrl = ServiceUrl(request, service);
        if (publication.LayerIndex is { } index && service.PrimaryProtocol is { } protocol
            && MetadataV2ServicePaths.ServiceTypes.Contains(protocol))
        {
            return $"{serviceUrl}/{index.ToString(CultureInfo.InvariantCulture)}";
        }
        return publication.Path is { Length: > 0 } path && path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal)
            ? request.BaseUrl.TrimEnd('/') + path
            : null;
    }

    // The service's (or, for a global document, the environment's) metadata after crosswalk inheritance, in the
    // shape the OGC capabilities writers read.
    public static MetadataV2ObjectMetadata ForCapabilities(MetadataV2Graph graph, MetadataV2Service? service)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var record = service is null
            ? DescriptiveMetadataResolver.ForCatalog(graph)
            : DescriptiveMetadataResolver.ForCapabilities(graph, service);
        return Project(service?.Metadata ?? graph.Metadata, record);
    }

    // A service resource (GeoServices REST service JSON) keeps its own title, description and keywords, so
    // undescribed services stay distinguishable, and inherits governance like every other emitter.
    public static MetadataV2ObjectMetadata ForServiceResource(MetadataV2Graph graph, MetadataV2Service service)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(service);
        return Project(service.Metadata, DescriptiveMetadataResolver.ForService(graph, service));
    }

    private static MetadataV2ObjectMetadata Project(MetadataV2ObjectMetadata metadata, DescriptiveMetadata record)
    {
        var contact = record.PointOfContact;
        return metadata with
        {
            Title = record.Title,
            Description = record.Description,
            Keywords = record.Keywords,
            Language = record.Language,
            License = record.License,
            Fees = record.Fees,
            AccessConstraints = record.AccessConstraints,
            Attribution = record.Attribution,
            Publisher = record.Publisher ?? contact?.Organization,
            ContactPoint = contact is null
                ? null
                : new MetadataV2ContactPoint { Name = contact.Name, Email = contact.Email, Url = contact.Url, Phone = contact.Phone },
            Contacts = record.Contacts,
            Links = record.Links,
        };
    }

    public static string ResolveOwner(MetadataV2ObjectMetadata metadata)
        => string.IsNullOrWhiteSpace(metadata.Publisher) ? "honua" : metadata.Publisher;
}

public sealed record PublishedMetadataRequest(MetadataV2GraphSnapshot Snapshot, ClaimsPrincipal Principal, string BaseUrl);

public sealed record PublishedMetadataService
{
    public required MetadataV2Service Service { get; init; }
    public required IReadOnlyList<MetadataV2Layer> Publications { get; init; }
    public required string Access { get; init; }
    public MetadataV2Object? FirstResource { get; init; }
    public string? Url { get; init; }
}

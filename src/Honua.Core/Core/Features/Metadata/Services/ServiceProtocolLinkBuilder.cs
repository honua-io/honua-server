// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Services;

public sealed record ServiceProtocolLinkContext(
    MetadataV2GraphSnapshot Snapshot,
    MetadataV2Service Service,
    string BaseUrl)
{
    public IReadOnlySet<string>? EnabledServerProtocols { get; init; }
}

public sealed record LayerProtocolLinkTarget(
    MetadataV2Layer Publication,
    MetadataV2Object Resource);

public static class ServiceProtocolLinkBuilder
{
    private const string JsonMediaType = "application/json";
    private const string GeoJsonMediaType = "application/geo+json";
    private const string XmlMediaType = "application/xml";
    private const string GrpcMediaType = "application/grpc";

    private readonly record struct ServiceRouteData(
        string BaseUrl,
        string GeoServicesPath,
        string EscapedServiceName);

    private readonly record struct LayerRouteData
    {
        public required string BaseUrl { get; init; }
        public required string GeoServicesPath { get; init; }
        public required string EscapedServiceName { get; init; }
        public required string EscapedCollectionId { get; init; }
        public int? LayerIndex { get; init; }
        public int? StorageLayerId { get; init; }
    }

    public static IReadOnlyList<string> ResolveEffectiveServiceProtocols(
        ServiceProtocolLinkContext context,
        IReadOnlyList<MetadataV2Layer> visiblePublications)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(visiblePublications);

        return CandidateProtocols(context.Service, context.EnabledServerProtocols)
            .Where(protocol => visiblePublications.Count == 0
                || visiblePublications.Any(pub => ServiceProtocols.IsProtocolEnabled(context.Service, pub, protocol)))
            .ToArray();
    }

    public static IReadOnlyList<string> ResolveEffectiveLayerProtocols(
        ServiceProtocolLinkContext context,
        MetadataV2Layer publication)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(publication);

        return CandidateProtocols(context.Service, context.EnabledServerProtocols)
            .Where(protocol => ServiceProtocols.IsProtocolEnabled(context.Service, publication, protocol))
            .ToArray();
    }

    public static IReadOnlyList<PublicCatalogProtocolLink> BuildServiceLinks(
        ServiceProtocolLinkContext context,
        IReadOnlyList<string> effectiveProtocols)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(effectiveProtocols);

        var routes = new ServiceRouteData(
            context.BaseUrl.TrimEnd('/'),
            BuildGeoServicesPath(context.Snapshot.Graph, context.Service),
            Uri.EscapeDataString(context.Service.EffectivePublicName));

        var links = new List<PublicCatalogProtocolLink>(effectiveProtocols.Count);
        foreach (var protocol in effectiveProtocols)
        {
            if (BuildServiceProtocolLink(protocol, routes) is { } link)
            {
                links.Add(link);
            }
        }

        return links;
    }

    public static IReadOnlyList<PublicCatalogProtocolLink> BuildLayerLinks(
        ServiceProtocolLinkContext context,
        LayerProtocolLinkTarget target,
        IReadOnlyList<string> effectiveProtocols)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(effectiveProtocols);

        var routes = new LayerRouteData
        {
            BaseUrl = context.BaseUrl.TrimEnd('/'),
            GeoServicesPath = BuildGeoServicesPath(context.Snapshot.Graph, context.Service),
            EscapedServiceName = Uri.EscapeDataString(context.Service.EffectivePublicName),
            EscapedCollectionId = Uri.EscapeDataString(ResolveCollectionIdentifier(context.Snapshot, target)),
            LayerIndex = target.Publication.LayerIndex,
            StorageLayerId = context.Snapshot.ResolveStorageLayerId(target.Publication, target.Resource),
        };

        var links = new List<PublicCatalogProtocolLink>(effectiveProtocols.Count);
        foreach (var protocol in effectiveProtocols)
        {
            AppendLayerProtocolLinks(links, protocol, routes);
        }

        return links;
    }

    private static IEnumerable<string> CandidateProtocols(
        MetadataV2Service service,
        IReadOnlySet<string>? enabledServerProtocols)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in service.Protocols)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var canonical = PublicCatalogQueryParser.NormalizeProtocolToken(raw) ?? raw.Trim();
            if (enabledServerProtocols is not null && !enabledServerProtocols.Contains(canonical))
            {
                continue;
            }

            if (seen.Add(canonical))
            {
                yield return canonical;
            }
        }
    }

    private static PublicCatalogProtocolLink? BuildServiceProtocolLink(string protocol, ServiceRouteData routes)
        => protocol switch
        {
            ServiceProtocols.FeatureServer => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/FeatureServer", Title = "GeoServices FeatureServer", MediaType = JsonMediaType },
            ServiceProtocols.MapServer => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/MapServer", Title = "GeoServices MapServer", MediaType = JsonMediaType },
            ServiceProtocols.ImageServer => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/ImageServer", Title = "GeoServices ImageServer", MediaType = JsonMediaType },
            ServiceProtocols.GPServer => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/GPServer", Title = "GeoServices GPServer", MediaType = JsonMediaType },
            ServiceProtocols.VectorTileServer => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/VectorTileServer", Title = "Vector Tile Server", MediaType = JsonMediaType },
            ServiceProtocols.OgcFeatures => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/ogc/features", Title = "OGC API - Features", MediaType = JsonMediaType },
            ServiceProtocols.OgcApiTiles => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/ogc/tiles", Title = "OGC API - Tiles", MediaType = JsonMediaType },
            ServiceProtocols.OgcApiMaps => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/ogc/maps", Title = "OGC API - Maps", MediaType = JsonMediaType },
            ServiceProtocols.OgcApiCoverages => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/ogc/coverages", Title = "OGC API - Coverages", MediaType = JsonMediaType },
            ServiceProtocols.OgcApiProcesses => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/ogc/processes", Title = "OGC API - Processes", MediaType = JsonMediaType },
            ServiceProtocols.Wms => new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/ogc/services/{routes.EscapedServiceName}/wms?service=WMS&request=GetCapabilities", Title = "WMS GetCapabilities", MediaType = XmlMediaType },
            ServiceProtocols.Wmts => new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/ogc/services/{routes.EscapedServiceName}/wmts?service=WMTS&request=GetCapabilities", Title = "WMTS GetCapabilities", MediaType = XmlMediaType },
            ServiceProtocols.Wfs20 => new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/wfs?service=WFS&request=GetCapabilities", Title = "WFS GetCapabilities", MediaType = XmlMediaType },
            ServiceProtocols.Wcs => new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/ogc/services/{routes.EscapedServiceName}/wcs?service=WCS&request=GetCapabilities", Title = "WCS GetCapabilities", MediaType = XmlMediaType },
            ServiceProtocols.Stac => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/stac", Title = "STAC Catalog", MediaType = JsonMediaType },
            ServiceProtocols.OData => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/odata", Title = "OData v4 Service", MediaType = JsonMediaType },
            ServiceProtocols.SensorThings => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/sensorthings/v1.1", Title = "OGC SensorThings API", MediaType = JsonMediaType },
            ServiceProtocols.Grpc => new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/honua.v1.FeatureService", Title = "gRPC FeatureService", MediaType = GrpcMediaType },
            _ => null,
        };

    private static void AppendLayerProtocolLinks(
        List<PublicCatalogProtocolLink> links,
        string protocol,
        LayerRouteData routes)
    {
        if (!TryAppendGeoServicesLayerLinks(links, protocol, routes))
        {
            AppendOgcAndOtherLayerLinks(links, protocol, routes);
        }
    }

    private static bool TryAppendGeoServicesLayerLinks(
        List<PublicCatalogProtocolLink> links,
        string protocol,
        LayerRouteData routes)
    {
        switch (protocol)
        {
            case ServiceProtocols.FeatureServer when routes.LayerIndex.HasValue:
                links.Add(new() { Protocol = protocol, Rel = "layer", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/FeatureServer/{routes.LayerIndex.Value.ToString(CultureInfo.InvariantCulture)}", Title = "FeatureServer Layer", MediaType = JsonMediaType });
                return true;
            case ServiceProtocols.MapServer when routes.LayerIndex.HasValue:
                links.Add(new() { Protocol = protocol, Rel = "layer", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/MapServer/{routes.LayerIndex.Value.ToString(CultureInfo.InvariantCulture)}", Title = "MapServer Layer", MediaType = JsonMediaType });
                return true;
            case ServiceProtocols.ImageServer:
                links.Add(new() { Protocol = protocol, Rel = "layer", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/ImageServer", Title = "ImageServer", MediaType = JsonMediaType });
                return true;
            case ServiceProtocols.VectorTileServer:
                links.Add(new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}{routes.GeoServicesPath}/VectorTileServer", Title = "Vector Tile Server", MediaType = JsonMediaType });
                if (routes.StorageLayerId.HasValue)
                {
                    links.Add(new() { Protocol = protocol, Rel = "tiles", Href = $"{routes.BaseUrl}/tiles/{routes.StorageLayerId.Value.ToString(CultureInfo.InvariantCulture)}/tile.json", Title = "Vector Tiles TileJSON", MediaType = JsonMediaType });
                }
                return true;
            default:
                return false;
        }
    }

    private static void AppendOgcAndOtherLayerLinks(
        List<PublicCatalogProtocolLink> links,
        string protocol,
        LayerRouteData routes)
    {
        switch (protocol)
        {
            case ServiceProtocols.OgcFeatures:
                links.Add(new() { Protocol = protocol, Rel = "collection", Href = $"{routes.BaseUrl}/ogc/features/collections/{routes.EscapedCollectionId}", Title = "OGC API - Features Collection", MediaType = JsonMediaType });
                links.Add(new() { Protocol = protocol, Rel = "items", Href = $"{routes.BaseUrl}/ogc/features/collections/{routes.EscapedCollectionId}/items", Title = "OGC API - Features Items", MediaType = GeoJsonMediaType });
                break;
            case ServiceProtocols.OgcApiTiles:
                links.Add(new() { Protocol = protocol, Rel = "collection", Href = $"{routes.BaseUrl}/ogc/tiles/collections/{routes.EscapedCollectionId}", Title = "OGC API - Tiles Collection", MediaType = JsonMediaType });
                break;
            case ServiceProtocols.OgcApiMaps:
                links.Add(new() { Protocol = protocol, Rel = "collection", Href = $"{routes.BaseUrl}/ogc/maps/collections/{routes.EscapedCollectionId}", Title = "OGC API - Maps Collection", MediaType = JsonMediaType });
                break;
            case ServiceProtocols.Stac:
                links.Add(new() { Protocol = protocol, Rel = "collection", Href = $"{routes.BaseUrl}/stac/collections/{routes.EscapedCollectionId}", Title = "STAC Collection", MediaType = JsonMediaType });
                break;
            case ServiceProtocols.Wms:
                links.Add(new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/ogc/services/{routes.EscapedServiceName}/wms?service=WMS&request=GetCapabilities", Title = "WMS GetCapabilities", MediaType = XmlMediaType });
                break;
            case ServiceProtocols.Wmts:
                links.Add(new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/ogc/services/{routes.EscapedServiceName}/wmts?service=WMTS&request=GetCapabilities", Title = "WMTS GetCapabilities", MediaType = XmlMediaType });
                break;
            case ServiceProtocols.Wfs20:
                links.Add(new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/wfs?service=WFS&request=GetCapabilities", Title = "WFS GetCapabilities", MediaType = XmlMediaType });
                break;
            case ServiceProtocols.Wcs:
                links.Add(new() { Protocol = protocol, Rel = "capabilities", Href = $"{routes.BaseUrl}/ogc/services/{routes.EscapedServiceName}/wcs?service=WCS&request=GetCapabilities", Title = "WCS GetCapabilities", MediaType = XmlMediaType });
                break;
            case ServiceProtocols.OData:
                links.Add(new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/odata", Title = "OData v4 Service", MediaType = JsonMediaType });
                break;
            case ServiceProtocols.Grpc:
                links.Add(new() { Protocol = protocol, Rel = "service", Href = $"{routes.BaseUrl}/honua.v1.FeatureService", Title = "gRPC FeatureService", MediaType = GrpcMediaType });
                break;
        }
    }

    private static string ResolveCollectionIdentifier(
        MetadataV2GraphSnapshot snapshot,
        LayerProtocolLinkTarget target)
    {
        if (!string.IsNullOrWhiteSpace(target.Publication.ServiceLocalId))
        {
            return target.Publication.ServiceLocalId;
        }

        if (snapshot.ResolveStorageLayerId(target.Publication, target.Resource) is { } storageLayerId)
        {
            return storageLayerId.ToString(CultureInfo.InvariantCulture);
        }

        return string.IsNullOrWhiteSpace(target.Resource.Metadata.Name)
            ? target.Publication.Metadata.Id
            : target.Resource.Metadata.Name;
    }

    private static string BuildGeoServicesPath(MetadataV2Graph graph, MetadataV2Service service)
    {
        var publicName = Uri.EscapeDataString(service.EffectivePublicName);
        var folder = ResolveFolderName(graph, service.FolderId);
        return folder is not null
            ? $"/rest/services/{Uri.EscapeDataString(folder)}/{publicName}"
            : $"/rest/services/{publicName}";
    }

    internal static string? ResolveFolderName(MetadataV2Graph graph, string? folderId)
    {
        if (string.IsNullOrWhiteSpace(folderId))
        {
            return null;
        }

        foreach (var folder in graph.Folders)
        {
            if (!folder.Deleted && string.Equals(folder.Metadata.Id, folderId, StringComparison.Ordinal))
            {
                return folder.Metadata.Name;
            }
        }

        return null;
    }
}

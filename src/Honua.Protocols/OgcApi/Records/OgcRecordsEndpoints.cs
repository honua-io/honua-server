// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Records.Models;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Honua.Protocols.Ogc.Api.Records;

internal static partial class OgcRecordsEndpoints
{
    internal const string CatalogCollectionId = "honua-catalog";
    private const int DefaultLimit = 10;
    private const int MaxLimit = 1_000;
    private const string FeatureServerProtocolName = "FeatureServer";
    private const string MapServerProtocolName = "MapServer";
    private const string OgcFeaturesProtocolName = "OgcFeatures";
    private const string StacProtocolName = "Stac";

    private static readonly HashSet<string> MetadataQueryParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "f"
    };

    private static readonly HashSet<string> ItemsQueryParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "f", "bbox", "datetime", "limit", "offset", "q", "ids", "type", "externalIds"
    };

    internal sealed class OgcRecordsEndpointsLog
    {
    }

    public static IEndpointRouteBuilder MapOgcRecordsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/ogc/records", HandleGetLandingPage)
            .WithDisplayName("OGC API Records Landing Page")
            .WithName("OgcRecordsLandingPage")
            .WithSummary("Get OGC API Records landing page")
            .WithTags("OGC API Records")
            .Produces<LandingPage>(200, MediaTypes.Json)
            .Produces(400);

        endpoints.MapGet("/ogc/records/openapi.json", HandleGetApiDefinition)
            .WithDisplayName("OGC API Records OpenAPI Specification")
            .WithName("OgcRecordsOpenApiSpec")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API Records")
            .WithDescription("The OpenAPI specification describes all available OGC API Records endpoints")
            .WithTags("OGC API Records")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .Produces<object>(200, MediaTypes.OpenApi)
            .Produces(400);

        endpoints.MapGet("/ogc/records/conformance", HandleGetConformance)
            .WithDisplayName("OGC API Records Conformance")
            .WithName("OgcRecordsConformance")
            .WithSummary("Get OGC API Records conformance declaration")
            .WithTags("OGC API Records")
            .Produces<ConformanceDeclaration>(200, MediaTypes.Json)
            .Produces(400);

        endpoints.MapGet("/ogc/records/collections", HandleGetCollections)
            .WithDisplayName("OGC API Records Collections")
            .WithName("OgcRecordsCollections")
            .WithSummary("List OGC API Records collections")
            .WithTags("OGC API Records")
            .Produces<OgcRecordCollectionsResponse>(200, MediaTypes.Json)
            .Produces(400);

        endpoints.MapGet("/ogc/records/collections/{collectionId}", HandleGetCollection)
            .WithDisplayName("OGC API Records Collection")
            .WithName("OgcRecordsCollection")
            .WithSummary("Get OGC API Records collection metadata")
            .WithTags("OGC API Records")
            .Produces<OgcRecordCollection>(200, MediaTypes.Json)
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/ogc/records/collections/{collectionId}/items", HandleGetItems)
            .WithDisplayName("OGC API Records Items")
            .WithName("OgcRecordsItems")
            .WithSummary("Search OGC API Records items")
            .WithTags("OGC API Records")
            .Produces<OgcRecordFeatureCollection>(200, MediaTypes.GeoJson)
            .Produces(400)
            .Produces(404);

        endpoints.MapGet("/ogc/records/collections/{collectionId}/items/{recordId}", HandleGetItem)
            .WithDisplayName("OGC API Records Item")
            .WithName("OgcRecordsItem")
            .WithSummary("Get an OGC API Records item by id")
            .WithTags("OGC API Records")
            .Produces<OgcRecordFeature>(200, MediaTypes.GeoJson)
            .Produces(400)
            .Produces(404)
            .Produces(406);

        return endpoints;
    }

    private static IResult HandleGetLandingPage(HttpContext context, string? f)
    {
        if (!TryPrepareMetadataResponse(context, f, out var outputFormat, out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var basePath = $"{baseUrl}/ogc/records";
        var links = OgcCoreMetadataUtilities.BuildLandingPageLinks(context, basePath, outputFormat);
        // OGC API - Records Part 1 /req/core/root-success (via OGC API - Common): the landing page
        // links the API definition. Clients that start from service-desc stop here without it.
        links.Add(Link.Create($"{basePath}/openapi.json", RelationTypes.ServiceDesc, MediaTypes.OpenApi, "API definition"));
        links.Add(Link.Create($"{basePath}/conformance", RelationTypes.Conformance, MediaTypes.Json, "Conformance declaration"));
        links.Add(Link.Create($"{basePath}/collections", RelationTypes.Data, MediaTypes.Json, "Record collections"));

        var landingPage = new LandingPage
        {
            Title = "Honua OGC API Records",
            Description = "Read-only metadata record discovery for Honua catalog services and layers.",
            Supports3d = false,
            Links = links.ToImmutable()
        };

        return OgcCommonUtilities.FormatMetadataResponse(
            landingPage,
            OgcRecordsJsonContext.Default.LandingPage,
            outputFormat,
            landingPage.Title);
    }

    private static IResult HandleGetApiDefinition(HttpContext context, string? f)
    {
        var validationError = OgcCommonUtilities.ValidateQueryParameters(context.Request, MetadataQueryParameters);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        if (!string.IsNullOrWhiteSpace(f) && !string.Equals(f, "json", StringComparison.OrdinalIgnoreCase))
        {
            return StandardErrorHelpers.CreateBadRequest(context, $"Unsupported format '{f}'. Supported formats: json.");
        }

        var maxLimit = ResolveMaxLimit(context);
        var document = OgcRecordsOpenApiDocument.Build(BaseUrlResolver.GetBaseUrl(context), Math.Min(DefaultLimit, maxLimit), maxLimit);
        return Results.Text(document, MediaTypes.OpenApi);
    }

    private static IResult HandleGetConformance(HttpContext context, string? f)
    {
        if (!TryPrepareMetadataResponse(context, f, out var outputFormat, out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var conformance = new ConformanceDeclaration
        {
            ConformsTo = ImmutableArray.Create(
                "http://www.opengis.net/spec/ogcapi-records-1/1.0/conf/core",
                "http://www.opengis.net/spec/ogcapi-records-1/1.0/conf/record-collection",
                "http://www.opengis.net/spec/ogcapi-records-1/1.0/conf/record-core",
                "http://www.opengis.net/spec/ogcapi-records-1/1.0/conf/record-geojson"),
            Links = OgcCoreMetadataUtilities.BuildConformanceLinks(
                context,
                $"{baseUrl}/ogc/records/conformance",
                outputFormat)
        };

        return OgcCommonUtilities.FormatMetadataResponse(
            conformance,
            OgcRecordsJsonContext.Default.ConformanceDeclaration,
            outputFormat,
            "Conformance");
    }

    private static IResult HandleGetCollections(HttpContext context, string? f)
    {
        if (!TryPrepareMetadataResponse(context, f, out var outputFormat, out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var response = new OgcRecordCollectionsResponse
        {
            Collections = ImmutableArray.Create(CreateCatalogCollection(baseUrl)),
            Links = ImmutableArray.Create(
                Link.Create($"{baseUrl}/ogc/records/collections", RelationTypes.Self, outputFormat, "Record collections"),
                Link.Create($"{baseUrl}/ogc/records", "parent", MediaTypes.Json, "Records landing page"))
        };

        return OgcCommonUtilities.FormatMetadataResponse(
            response,
            OgcRecordsJsonContext.Default.OgcRecordCollectionsResponse,
            outputFormat,
            "Record collections");
    }

    private static IResult HandleGetCollection(string collectionId, HttpContext context, string? f)
    {
        if (!IsCatalogCollection(collectionId))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Record collection '{collectionId}' not found.");
        }

        if (!TryPrepareMetadataResponse(context, f, out var outputFormat, out var errorResult))
        {
            return errorResult!;
        }

        var collection = CreateCatalogCollection(BaseUrlResolver.GetBaseUrl(context));
        return OgcCommonUtilities.FormatMetadataResponse(
            collection,
            OgcRecordsJsonContext.Default.OgcRecordCollection,
            outputFormat,
            collection.Title ?? collection.Id);
    }

    private static async Task<IResult> HandleGetItems(
        string collectionId,
        HttpContext context,
        string? f,
        string? bbox,
        string? datetime,
        int? limit,
        int? offset,
        string? q,
        string? ids,
        string? type,
        string? externalIds,
        [FromServices] IMetadataV2GraphProvider graphProvider)
    {
        if (!IsCatalogCollection(collectionId))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Record collection '{collectionId}' not found.");
        }

        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var customFields = OgcRecordCustomFields.ForRequest(snapshot.Graph.CustomFieldSchemas, context.Request);
        var validationError = OgcCommonUtilities.ValidateQueryParameters(
            context.Request, customFields.AllowedQueryParameters(ItemsQueryParameters));
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        var (formatError, contentType) = PrepareItemsFormat(context, f);
        if (formatError is not null)
        {
            return formatError;
        }

        var maxLimit = ResolveMaxLimit(context);
        var (pageLimit, pageOffset, pageError) = ParseLimitOffset(limit, offset, maxLimit);
        if (pageError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, pageError);
        }

        if (!TryParseBbox(bbox, out var bboxFilter, out var bboxError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, bboxError!);
        }

        if (!TryParseDatetime(datetime, out var datetimeFilter, out var datetimeError))
        {
            return StandardErrorHelpers.CreateBadRequest(context, datetimeError!);
        }

        var records = await BuildVisibleRecordsAsync(context, graphProvider, cancellationToken).ConfigureAwait(false);
        var filtered = ApplyFilters(records, bboxFilter, datetimeFilter, q, ids, type, externalIds)
            .Where(record => customFields.Matches(record.Descriptive.CustomFields)).ToArray();
        var page = filtered.Skip(pageOffset).Take(pageLimit).Select(record => record.Feature).ToImmutableArray();
        var facets = customFields.Facets(filtered.Select(record => record.Descriptive.CustomFields).ToArray());

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var links = BuildItemsLinks(context, baseUrl, collectionId, filtered.Length, pageLimit, pageOffset);
        var response = new OgcRecordFeatureCollection
        {
            Features = page,
            NumberMatched = filtered.Length,
            NumberReturned = page.Length,
            Facets = facets,
            Links = links
        };

        return Results.Json(response, OgcRecordsJsonContext.Default.OgcRecordFeatureCollection, contentType);
    }

    internal static (IResult? Error, string ContentType) PrepareItemsFormat(HttpContext context, string? f)
    {
        if (!OgcCommonUtilities.TryGetOutputFormat(
                f, context,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["json"] = MediaTypes.GeoJson,
                    ["geojson"] = MediaTypes.GeoJson,
                },
                [MediaTypes.GeoJson, MediaTypes.Json], MediaTypes.GeoJson,
                out var contentType, out var formatError))
        {
            return (OgcCommonUtilities.CreateFormatError(context, formatError), contentType);
        }

        context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.Accept);

        return (null, contentType);
    }

    private static async Task<IResult> HandleGetItem(
        string collectionId,
        string recordId,
        HttpContext context,
        string? f,
        [FromServices] IMetadataV2GraphProvider graphProvider)
    {
        if (!IsCatalogCollection(collectionId))
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Record collection '{collectionId}' not found.");
        }

        var validationError = OgcCommonUtilities.ValidateQueryParameters(context.Request, MetadataQueryParameters);
        if (validationError is not null)
        {
            return StandardErrorHelpers.CreateBadRequest(context, validationError.Value ?? "Invalid query parameters.");
        }

        if (OgcRecordMetadataFormats.FormatParameterError(f) is { } formatError)
        {
            return StandardErrorHelpers.CreateBadRequest(context, formatError);
        }

        var cancellationToken = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        var records = await BuildVisibleRecordsAsync(context, graphProvider, cancellationToken).ConfigureAwait(false);
        var record = records.FirstOrDefault(candidate =>
            RecordIdEquals(candidate.Feature.Id, recordId));
        if (record is null)
        {
            return StandardErrorHelpers.CreateNotFound(context, $"Record '{recordId}' not found.");
        }

        return WriteRecord(context, record, f);
    }

    // The record varies by Accept: GeoJSON, or one of the metadata encodings its kind allows.
    private static IResult WriteRecord(HttpContext context, CatalogRecord record, string? f)
    {
        context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.Accept);
        var negotiation = OgcRecordMetadataFormats.Negotiate(context.Request, f, record.Descriptive.Kind);
        if (NegotiationProblem(context, negotiation) is { } problem)
        {
            return problem;
        }

        return negotiation.Format == OgcRecordOutputFormat.GeoJson
            ? Results.Json(record.Feature, OgcRecordsJsonContext.Default.OgcRecordFeature, MediaTypes.GeoJson)
            : OgcRecordMetadataFormats.Write(
                negotiation.Format, record.Descriptive, record.Feature.Links.First(link => link.Rel == RelationTypes.Self).Href);
    }

    private static IResult? NegotiationProblem(HttpContext context, OgcRecordFormatNegotiation negotiation) => negotiation.ErrorStatus switch
    {
        null => null,
        StatusCodes.Status406NotAcceptable => StandardErrorHelpers.CreateNotAcceptable(context, negotiation.Error!),
        _ => StandardErrorHelpers.CreateBadRequest(context, negotiation.Error!),
    };

    private static OgcRecordCollection CreateCatalogCollection(string baseUrl) => new()
    {
        Id = CatalogCollectionId,
        Title = "Honua Catalog Records",
        Description = "Read-only records projected from published Honua services and layers.",
        Links = ImmutableArray.Create(
            Link.Create($"{baseUrl}/ogc/records/collections/{CatalogCollectionId}", RelationTypes.Self, MediaTypes.Json, "Honua Catalog Records"),
            Link.Create($"{baseUrl}/ogc/records/collections/{CatalogCollectionId}/items", RelationTypes.Items, MediaTypes.GeoJson, "Records"),
            Link.Create($"{baseUrl}/ogc/records/collections", "parent", MediaTypes.Json, "Record collections"))
    };

    private static async Task<List<CatalogRecord>> BuildVisibleRecordsAsync(
        HttpContext context,
        IMetadataV2GraphProvider graphProvider,
        CancellationToken cancellationToken)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var records = new List<CatalogRecord>();
        var transformService = context.RequestServices.GetService<ICoordinateTransformService>();
        var resourceBboxes = new Dictionary<string, ImmutableArray<double>?>();
        var visibleResources = new Dictionary<string, MetadataV2Object?>(StringComparer.Ordinal);

        async Task<MetadataV2Object?> GetVisibleResourceAsync(MetadataV2Object resource)
        {
            if (!visibleResources.TryGetValue(resource.Metadata.Id, out var visible))
            {
                visible = await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
                    context, resource, cancellationToken).ConfigureAwait(false);
                visibleResources.Add(resource.Metadata.Id, visible);
            }

            return visible;
        }

        async Task<ImmutableArray<double>?> GetBboxAsync(MetadataV2Object resource)
        {
            if (!resourceBboxes.TryGetValue(resource.Metadata.Id, out var result))
            {
                var bbox = resource.ReadBbox();
                var srid = resource.ReadSrid();
                (double MinLon, double MinLat, double MaxLon, double MaxLat)? extent = bbox is not null && srid.HasValue
                    ? await OgcExtentTransformer.TryTransformExtentToCrs84Async(
                        bbox.West, bbox.South, bbox.East, bbox.North,
                        srid.Value, transformService, cancellationToken).ConfigureAwait(false)
                    : null;
                result = extent.HasValue
                    ? ImmutableArray.Create(extent.Value.MinLon, extent.Value.MinLat, extent.Value.MaxLon, extent.Value.MaxLat)
                    : null;
                resourceBboxes.Add(resource.Metadata.Id, result);
            }

            return result;
        }

        var resourceCatalogRecords = new List<CatalogRecord>();

        // Resource-level records: one per resource, attributed to its primary publication's service.
        var resourceRecords = snapshot.Graph.Resources
            .Select(resource =>
            {
                var publications = TenantScopeHelpers.FilterVisiblePublications(
                        context, snapshot, snapshot.Index.PublicationsByResource[resource.Metadata.Id])
                    .Where(snapshot.IsRoutable)
                    .ToArray();
                var primary = publications.FirstOrDefault(p => p.IsPrimary) ?? publications.FirstOrDefault();
                return (Resource: resource, Primary: primary);
            })
            .Where(item => item.Primary is not null)
            .OrderBy(item => item.Primary!.Metadata.Id, StringComparer.Ordinal);
        var resourceRecordIds = new HashSet<string>(StringComparer.Ordinal);
        var recordPublications = new Dictionary<string, MetadataV2Layer>(StringComparer.Ordinal);
        foreach (var item in resourceRecords)
        {
            var resource = item.Resource;
            var primary = item.Primary!;
            MetadataV2Service? primaryService = snapshot.Index.ServicesById.TryGetValue(primary.ServiceId, out var svc)
                ? svc
                : null;

            // honua-allow: HN0006b Local helper GetVisibleResourceAsync calls CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync on the next line.
            if (!await AccessPolicyHelpers.IsResourceAccessibleAsync(
                    context, resource, primaryService, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            if (await GetVisibleResourceAsync(resource).ConfigureAwait(false) is not { } visibleResource)
            {
                continue;
            }

            var record = CreateResourceRecord(visibleResource, primary, primaryService, snapshot, baseUrl,
                await GetBboxAsync(visibleResource).ConfigureAwait(false));
            if (resourceRecordIds.Add(record.Feature.Id))
            {
                resourceCatalogRecords.Add(record);
                recordPublications.Add(resource.Metadata.Id, primary);
            }
        }


        // Service-level records: one public record per service name. The V2 graph can
        // contain multiple protocol-specific service rows with the same public name
        // (for example FeatureServer/MapServer/STAC views), but Records should expose
        // the public service once with merged protocol links.
        // codeql[cs/linq/missed-select]: skips service groups with no visible publication before merging protocol links
        foreach (var services in (snapshot.Graph.Services
                     .GroupBy(s => s.Metadata.Name, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)).Select(serviceGroup => serviceGroup.ToArray()))
        {
            var visiblePublicationList = new List<(MetadataV2Service Service, MetadataV2Layer Publication, MetadataV2Object? Resource)>();
            foreach (var candidate in services
                .SelectMany(service => TenantScopeHelpers.FilterVisiblePublications(
                        context, snapshot, snapshot.Index.PublicationsByService[service.Metadata.Id])
                    .Select(p => (Service: service, Publication: p, Resource: snapshot.ResolveResource(p))))
                .Where(t => snapshot.IsRoutable(t.Publication))
                .OrderBy(t => snapshot.ResolveStorageLayerId(t.Publication) ?? int.MaxValue))
            {
                // honua-allow: HN0006b Local helper GetVisibleResourceAsync calls CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync in the same condition.
                if (await AccessPolicyHelpers.IsResourceAccessibleAsync(
                        context, candidate.Resource!, candidate.Service, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false)
                    && await GetVisibleResourceAsync(candidate.Resource!).ConfigureAwait(false) is { } visibleResource)
                {
                    visiblePublicationList.Add((candidate.Service, candidate.Publication, visibleResource));
                }
            }
            var visiblePublications = visiblePublicationList.ToArray();
            if (visiblePublications.Length == 0)
            {
                continue;
            }

            var representative = visiblePublications[0].Service with
            {
                Protocols = visiblePublications
                    .SelectMany(tuple => tuple.Service.Protocols)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
            };
            // Transform each resource before combining extents from different CRSs.
            foreach (var publication in visiblePublications)
            {
                await GetBboxAsync(publication.Resource!).ConfigureAwait(false);
            }

            records.Add(CreateServiceRecord(
                representative,
                visiblePublications
                    .Where(item => recordPublications.ContainsKey(item.Resource!.Metadata.Id))
                    .Select(item => (recordPublications[item.Resource!.Metadata.Id], item.Resource)).ToArray()!,
                snapshot,
                baseUrl,
                OgcRecordTime.Union(visiblePublications.Select(publication => DescriptiveMetadataResolver.VisibleTemporalExtent(publication.Resource!))),
                CombineBboxes(visiblePublications.Select(p => resourceBboxes[p.Resource!.Metadata.Id]))));
        }


        records.AddRange(resourceCatalogRecords);
        return records;
    }

    private static CatalogRecord CreateServiceRecord(
        MetadataV2Service service,
        (MetadataV2Layer Publication, MetadataV2Object? Resource)[] visiblePublications,
        MetadataV2GraphSnapshot snapshot,
        string baseUrl,
        MetadataV2TimeRange? time,
        ImmutableArray<double>? bbox)
    {
        var serviceMetadata = service.Metadata
            ?? throw new InvalidOperationException("Metadata v2 service metadata is required.");
        var servicePath = baseUrl + GeoServicesServiceUrls.CanonicalPath(snapshot.Graph, service);
        var links = ImmutableArray.CreateBuilder<Link>();
        var selfHref = $"{baseUrl}/ogc/records/collections/{CatalogCollectionId}/items/{Uri.EscapeDataString($"service:{serviceMetadata.Name}")}";
        links.Add(Link.Create(selfHref, RelationTypes.Self, MediaTypes.GeoJson, serviceMetadata.Title ?? service.EffectivePublicName));
        links.AddRange(OgcRecordMetadataFormats.AlternateLinks(selfHref, DescribedItemKind.Service));
        var accessPoints = new List<OgcRecordAccessPoint>();
        foreach (var protocol in new[] { FeatureServerProtocolName, MapServerProtocolName }.Where(name => IsProtocolEnabled(service, name)))
        {
            accessPoints.Add(EsriRestAccessPoint($"{servicePath}/{protocol}", protocol));
        }

        links.AddRange(accessPoints.Select(point => point.ToLink()));

        var layerIds = visiblePublications
            .Select(static item => item.Publication.Metadata.Id)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        var descriptive = OgcRecordAccessPoint.Describe(DescriptiveMetadataResolver.ForService(snapshot.Graph, service), accessPoints, bbox);
        links.AddRange(OgcRecordDescriptive.GovernanceLinks(descriptive));
        var properties = OgcRecordDescriptive.Apply(new OgcRecordProperties
        {
            Type = "service",
            ResourceType = "Service",
            ExternalIds = ImmutableArray.Create(serviceMetadata.Name),
            LayerIds = layerIds
        }, descriptive);

        return new CatalogRecord(
            new OgcRecordFeature
            {
                Id = $"service:{serviceMetadata.Name}",
                Time = OgcRecordTime.ToRecordTime(time),
                Geometry = CreateExtentGeometry(bbox),
                Bbox = bbox,
                Properties = properties,
                Links = links.ToImmutable()
            },
            bbox,
            Time: time,
            ExternalIds: [serviceMetadata.Name],
            SearchText: BuildSearchText(
                [
                    $"service:{serviceMetadata.Name}",
                    serviceMetadata.Name,
                    serviceMetadata.Title,
                    serviceMetadata.Description,
                    .. descriptive.Keywords,
                    .. descriptive.Themes,
                    .. OgcRecordCustomFields.SearchValues(descriptive.CustomFields)
                ]))
        {
            Descriptive = descriptive,
        };
    }

    private static OgcRecordAccessPoint EsriRestAccessPoint(string href, string title) => new()
    {
        Href = href,
        Rel = RelationTypes.Alternate,
        Protocol = OgcRecordAccessPoint.GeoServicesRestProtocol,
        MediaType = MediaTypes.Json,
        Title = title,
    };

    private static CatalogRecord CreateResourceRecord(
        MetadataV2Object resource,
        MetadataV2Layer publication,
        MetadataV2Service? service,
        MetadataV2GraphSnapshot snapshot,
        string baseUrl,
        ImmutableArray<double>? bbox)
    {
        var publicationId = publication.Metadata.Id;
        var collectionId = Uri.EscapeDataString(
            LayerValidationHelpers.AdvertisedCollectionId(snapshot, publication, resource) ?? resource.Metadata.Id);

        var links = ImmutableArray.CreateBuilder<Link>();
        var selfHref = $"{baseUrl}/ogc/records/collections/{CatalogCollectionId}/items/{Uri.EscapeDataString($"layer:{publicationId}")}";
        links.Add(Link.Create(selfHref, RelationTypes.Self, MediaTypes.GeoJson, resource.Metadata.Name));
        links.AddRange(OgcRecordMetadataFormats.AlternateLinks(selfHref, DescribedItemKind.Dataset));

        var accessPoints = new List<OgcRecordAccessPoint>();
        if (IsProtocolEnabled(service, OgcFeaturesProtocolName))
        {
            var collectionHref = $"{baseUrl}/ogc/features/collections/{collectionId}";
            accessPoints.Add(new() { Href = collectionHref, Rel = RelationTypes.Alternate, Protocol = OgcRecordAccessPoint.OgcApiFeaturesProtocol, MediaType = MediaTypes.Json, Title = "OGC API Features collection" });
            accessPoints.Add(new() { Href = $"{collectionHref}/items", Rel = RelationTypes.Data, Protocol = OgcRecordAccessPoint.OgcApiFeaturesProtocol, MediaType = MediaTypes.GeoJson, Title = "OGC API Features items" });
        }

        if (IsProtocolEnabled(service, StacProtocolName))
        {
            accessPoints.Add(new() { Href = $"{baseUrl}/stac/collections/{collectionId}", Rel = RelationTypes.Alternate, Protocol = OgcRecordAccessPoint.StacProtocol, MediaType = MediaTypes.Json, Title = "STAC collection" });
        }

        if (service is { } featureServerService &&
            IsProtocolEnabled(featureServerService, FeatureServerProtocolName) &&
            publication.LayerIndex is int serviceLayerIndex)
        {
            accessPoints.Add(EsriRestAccessPoint(
                $"{baseUrl}{GeoServicesServiceUrls.CanonicalPath(snapshot.Graph, featureServerService)}/FeatureServer/{serviceLayerIndex}", "FeatureServer layer"));
        }

        links.AddRange(accessPoints.Select(point => point.ToLink()));
        var descriptive = OgcRecordAccessPoint.Describe(
            DescriptiveMetadataResolver.ForDataset(snapshot.Graph, new(resource, service, publication)), accessPoints, bbox);
        links.AddRange(OgcRecordDescriptive.GovernanceLinks(descriptive));
        var properties = OgcRecordDescriptive.Apply(new OgcRecordProperties
        {
            Type = "dataset",
            ResourceType = "Layer",
            GeometryType = resource.ReadGeometryType().ToString(),
            ExternalIds = ImmutableArray.Create(publicationId, resource.Metadata.Name)
        }, descriptive);

        return new CatalogRecord(
            new OgcRecordFeature
            {
                Id = $"layer:{publicationId}",
                Time = OgcRecordTime.ToRecordTime(descriptive.TemporalExtent),
                Geometry = CreateExtentGeometry(bbox),
                Bbox = bbox,
                Properties = properties,
                Links = links.ToImmutable()
            },
            bbox,
            Time: descriptive.TemporalExtent,
            ExternalIds: [publicationId, resource.Metadata.Name],
            SearchText: BuildSearchText(
                [
                    $"layer:{publicationId}",
                    publicationId,
                    resource.Metadata.Name,
                    properties.Title,
                    properties.Description,
                    .. descriptive.Keywords,
                    .. descriptive.Themes,
                    .. OgcRecordCustomFields.SearchValues(descriptive.CustomFields)
                ]))
        {
            Descriptive = descriptive,
        };
    }

    private static OgcRecordGeometry? CreateExtentGeometry(ImmutableArray<double>? bbox)
    {
        if (bbox is not { Length: 4 } extent)
        {
            return null;
        }

        var west = extent[0];
        var south = extent[1];
        var east = extent[2];
        var north = extent[3];
        return new OgcRecordGeometry
        {
            Coordinates =
            [
                [
                    [west, south],
                    [east, south],
                    [east, north],
                    [west, north],
                    [west, south]
                ]
            ]
        };
    }

    private static string BuildSearchText(params string?[] segments)
        => string.Join(' ', segments.Where(segment => !string.IsNullOrWhiteSpace(segment)));

    private static IEnumerable<CatalogRecord> ApplyFilters(
        IEnumerable<CatalogRecord> records,
        BboxFilter? bbox,
        DateTimeFilter? datetime,
        string? q,
        string? ids,
        string? type,
        string? externalIds)
    {
        var idSet = SplitCsv(ids, StringComparer.Ordinal);
        var typeSet = SplitCsv(type, StringComparer.OrdinalIgnoreCase);
        var externalIdSet = SplitCsv(externalIds, StringComparer.OrdinalIgnoreCase);
        var terms = string.IsNullOrWhiteSpace(q)
            ? Array.Empty<string>()
            : q.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var record in records)
        {
            if (idSet.Count > 0 && !idSet.Any(id => RecordIdEquals(record.Feature.Id, id)))
            {
                continue;
            }

            if (typeSet.Count > 0 && !typeSet.Contains(record.Feature.Properties.Type))
            {
                continue;
            }

            if (externalIdSet.Count > 0 && !record.ExternalIds.Any(externalIdSet.Contains))
            {
                continue;
            }

            // OGC API - Records defines q as a comma-separated list of search terms
            // with OR semantics. A term may itself contain whitespace; splitting on
            // whitespace made client-generated `q=foo,bar` behave as an AND query and
            // broke catalog clients.
            if (terms.Length > 0 &&
                !terms.Any(term => record.SearchText.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (bbox is not null && (record.Bbox is null || !Intersects(record.Bbox.Value, bbox)))
            {
                continue;
            }

            // A record whose data has no known time span is not constrained by datetime.
            if (datetime is not null && OgcRecordTime.IsKnown(record.Time) && !datetime.Intersects(record.Time!))
            {
                continue;
            }

            yield return record;
        }
    }

    internal static ImmutableArray<Link> BuildItemsLinks(
        HttpContext context,
        string baseUrl,
        string collectionId,
        int numberMatched,
        int limit,
        int offset)
    {
        var links = ImmutableArray.CreateBuilder<Link>();
        var currentPath = $"{baseUrl}/ogc/records/collections/{Uri.EscapeDataString(collectionId)}/items";
        links.Add(Link.Create($"{currentPath}{context.Request.QueryString}", RelationTypes.Self, MediaTypes.GeoJson, "Records"));
        links.Add(Link.Create($"{baseUrl}/ogc/records/collections/{Uri.EscapeDataString(collectionId)}", "collection", MediaTypes.Json, "Record collection"));

        var nextOffset = (long)offset + limit;
        if (nextOffset < numberMatched)
        {
            links.Add(Link.Create(BuildPagedHref(context, currentPath, limit, (int)nextOffset), "next", MediaTypes.GeoJson, "Next page"));
        }

        if (offset > 0)
        {
            var previousOffset = Math.Max(0, offset - limit);
            links.Add(Link.Create(BuildPagedHref(context, currentPath, limit, previousOffset), "prev", MediaTypes.GeoJson, "Previous page"));
        }

        return links.ToImmutable();
    }

    private static string BuildPagedHref(HttpContext context, string currentPath, int limit, int offset)
    {
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(context.Request.QueryString.Value);
        query["limit"] = limit.ToString(CultureInfo.InvariantCulture);
        query["offset"] = offset.ToString(CultureInfo.InvariantCulture);
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
            currentPath,
            query.SelectMany(pair => pair.Value.Select(value => new KeyValuePair<string, string?>(pair.Key, value))));
    }

    private static bool TryPrepareMetadataResponse(HttpContext context, string? f, out string outputFormat, out IResult? errorResult)
        => OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
            context,
            f,
            MetadataQueryParameters,
            out outputFormat,
            out errorResult);

    internal static int ResolveMaxLimit(HttpContext? context)
        => context?.RequestServices?.GetService<IOptions<LimitsOptions>>()?.Value.MaxPageSize is > 0 and var configured
            ? configured
            : MaxLimit;

    internal static (int PageLimit, int PageOffset, string? Error) ParseLimitOffset(int? limit, int? offset, int maxLimit)
    {
        var pageLimit = limit ?? Math.Min(DefaultLimit, maxLimit);
        var pageOffset = offset ?? 0;

        if (pageLimit < 1)
        {
            return (pageLimit, pageOffset, "limit must be greater than or equal to 1.");
        }

        // OGC API - Features Part 1 §7.15.4: a limit above the maximum SHALL NOT result in an
        // error; the maximum is used instead, and the paging links carry the applied value.
        pageLimit = Math.Min(pageLimit, maxLimit);

        if (pageOffset < 0)
        {
            return (pageLimit, pageOffset, "offset must be greater than or equal to 0.");
        }

        return (pageLimit, pageOffset, null);
    }

    internal static bool TryParseBbox(string? value, out BboxFilter? bbox, out string? error)
    {
        bbox = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is not (4 or 6))
        {
            error = "bbox must contain four (minx,miny,maxx,maxy) or six (minx,miny,minz,maxx,maxy,maxz) comma-separated numbers.";
            return false;
        }

        if (parts.Length == 6 &&
            (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var minZ) ||
             !double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxZ) ||
             !double.IsFinite(minZ) ||
             !double.IsFinite(maxZ) ||
             minZ > maxZ))
        {
            error = "bbox values must be finite and ordered as minx,miny,minz,maxx,maxy,maxz.";
            return false;
        }

        var parsed = BoundingBoxOrdinates.Parse(parts);
        if (!parsed.Succeeded)
        {
            error = "bbox must contain four (minx,miny,maxx,maxy) or six (minx,miny,minz,maxx,maxy,maxz) comma-separated numbers.";
            return false;
        }

        // minX > maxX is permitted: per RFC 7946 §5.2 and the OGC API bbox parameter,
        // west > east means the box crosses the antimeridian and must be honored.
        var (minX, minY, maxX, maxY) = BoundingBoxOrdinates.Horizontal(parsed.Ordinates);
        if (minY > maxY || minX is < -180 or > 180 || maxX is < -180 or > 180 ||
            minY is < -90 or > 90 || maxY is < -90 or > 90 ||
            (parsed.Ordinates.Length == 6 && parsed.Ordinates[2] > parsed.Ordinates[5]))
        {
            error = "bbox values must be within CRS84 bounds (-180,-90,180,90) and ordered as minx,miny,maxx,maxy.";
            return false;
        }

        bbox = new BboxFilter(minX, minY, maxX, maxY);
        return true;
    }

    internal static bool TryParseDatetime(string? value, out DateTimeFilter? filter, out string? error)
    {
        filter = null;
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var parts = value.Split('/');
        if (parts.Length > 2)
        {
            error = "datetime must be an RFC 3339 instant or interval.";
            return false;
        }

        if (parts.Length == 2 &&
            string.Equals(parts[0], "..", StringComparison.Ordinal) &&
            string.Equals(parts[1], "..", StringComparison.Ordinal))
        {
            error = "datetime interval cannot have both bounds open.";
            return false;
        }

        if (!TryParseDatePart(parts[0], allowOpenBound: parts.Length == 2, out var start))
        {
            error = "datetime start is not a valid RFC 3339 value.";
            return false;
        }

        DateTimeOffset? end = start;
        if (parts.Length == 2 && !TryParseDatePart(parts[1], allowOpenBound: true, out end))
        {
            error = "datetime end is not a valid RFC 3339 value.";
            return false;
        }

        error = ValidateDateTimeInterval(start, end);
        filter = error is null ? new DateTimeFilter(start, end) : null;
        return error is null;
    }

    private static string? ValidateDateTimeInterval(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (start is null && end is null)
        {
            return "datetime must contain at least one RFC 3339 instant.";
        }

        return start > end ? "datetime start must be less than or equal to datetime end." : null;
    }

    private static bool TryParseDatePart(string value, bool allowOpenBound, out DateTimeOffset? result)
    {
        result = null;
        if (string.Equals(value, "..", StringComparison.Ordinal))
        {
            return allowOpenBound;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (Rfc3339DateTime().IsMatch(value) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            result = parsed;
            return true;
        }

        return false;
    }

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?([Zz]|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Rfc3339DateTime();

    private static ImmutableArray<double>? CombineBboxes(IEnumerable<ImmutableArray<double>?> extents)
    {
        var bboxes = extents.Where(b => b.HasValue).Select(b => b!.Value).ToArray();
        if (bboxes.Length == 0)
        {
            return null;
        }

        return ImmutableArray.Create(
            bboxes.Min(b => b[0]),
            bboxes.Min(b => b[1]),
            bboxes.Max(b => b[2]),
            bboxes.Max(b => b[3]));
    }

    private static bool Intersects(ImmutableArray<double> recordBbox, BboxFilter filter)
    {
        if (recordBbox.Length != 4 || recordBbox[1] > filter.MaxY || recordBbox[3] < filter.MinY)
        {
            return false;
        }

        // A filter with MinX > MaxX crosses the antimeridian (RFC 7946 §5.2) and
        // represents the union [MinX, 180] ∪ [-180, MaxX].
        return filter.MinX > filter.MaxX
            ? recordBbox[2] >= filter.MinX || recordBbox[0] <= filter.MaxX
            : recordBbox[0] <= filter.MaxX && recordBbox[2] >= filter.MinX;
    }

    private static HashSet<string> SplitCsv(string? value, StringComparer comparer)
        => string.IsNullOrWhiteSpace(value)
            ? new HashSet<string>(comparer)
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(comparer);

    private static bool RecordIdEquals(string canonicalId, string requestedId)
        => canonicalId.StartsWith("service:", StringComparison.Ordinal)
            ? string.Equals(canonicalId, requestedId, StringComparison.OrdinalIgnoreCase)
            : string.Equals(canonicalId, requestedId, StringComparison.Ordinal);

    private static bool IsCatalogCollection(string collectionId)
        => string.Equals(collectionId, CatalogCollectionId, StringComparison.OrdinalIgnoreCase);

    private static bool IsProtocolEnabled(MetadataV2Service? service, string protocol)
        => service?.Protocols.Any(enabled => string.Equals(enabled, protocol, StringComparison.OrdinalIgnoreCase)) == true;

    private sealed record CatalogRecord(
        OgcRecordFeature Feature,
        ImmutableArray<double>? Bbox,
        MetadataV2TimeRange? Time,
        string[] ExternalIds,
        string SearchText)
    {
        // The resolved descriptive metadata the ISO and DCAT encodings of this record are written from.
        public required DescriptiveMetadata Descriptive { get; init; }
    }

    internal sealed record BboxFilter(double MinX, double MinY, double MaxX, double MaxY);

    internal sealed record DateTimeFilter(DateTimeOffset? Start, DateTimeOffset? End)
    {
        public bool Intersects(MetadataV2TimeRange span)
            => (End is null || span.Start is null || span.Start.Value <= End.Value) &&
               (Start is null || span.End is null || span.End.Value >= Start.Value);
    }
}

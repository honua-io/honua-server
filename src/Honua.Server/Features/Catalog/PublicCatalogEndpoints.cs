// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Capabilities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Honua.Server.Features.Catalog;

internal static class PublicCatalogEndpoints
{
    private const string NotFoundMessage = "Catalog resource not found.";

    private static readonly Dictionary<string, string> CapabilityToProtocol =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["serve.geoservices-featureserver"] = ServiceProtocols.FeatureServer,
            ["serve.geoservices-mapserver"] = ServiceProtocols.MapServer,
            ["serve.geoservices-imageserver"] = ServiceProtocols.ImageServer,
            ["serve.geoservices-vectortileserver"] = ServiceProtocols.VectorTileServer,
            ["serve.vector-tiles"] = ServiceProtocols.VectorTileServer,
            ["serve.ogc-api-features"] = ServiceProtocols.OgcFeatures,
            ["serve.ogc-api-tiles"] = ServiceProtocols.OgcApiTiles,
            ["serve.ogc-api-maps"] = ServiceProtocols.OgcApiMaps,
            ["serve.ogc-api-coverages"] = ServiceProtocols.OgcApiCoverages,
            ["process.ogc-api-processes"] = ServiceProtocols.OgcApiProcesses,
            ["serve.wms"] = ServiceProtocols.Wms,
            ["serve.wmts"] = ServiceProtocols.Wmts,
            ["serve.wfs"] = ServiceProtocols.Wfs20,
            ["serve.wcs"] = ServiceProtocols.Wcs,
            ["serve.stac"] = ServiceProtocols.Stac,
            ["serve.odata"] = ServiceProtocols.OData,
            ["serve.sensorthings"] = ServiceProtocols.SensorThings,
            ["serve.grpc"] = ServiceProtocols.Grpc,
            ["transport.grpc"] = ServiceProtocols.Grpc,
            ["serve.elevation"] = ServiceProtocols.Elevation,
            ["serve.terrain-quantized-mesh"] = ServiceProtocols.Terrain,
        };

    public static void MapPublicCatalogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup("/api/v{version:apiVersion}/catalog")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Catalog")
            .AllowAnonymous()
            .CacheOutput(policy => policy.NoCache())
            .WithMetadata(CurrentConfigurationRequiredMetadata.Instance);

        group.MapGet("", HandleSearchAsync)
            .WithName("SearchPublicCatalog")
            .WithDisplayName("Search Public Catalog")
            .WithSummary("Lists and searches visible, advertised services, layers, and folders with leak-free facets, bbox/time filtering, and keyset paging.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<ApiResponse<PublicCatalogSearchResponse>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status400BadRequest)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound);

        group.MapGet("/services/{serviceId}", HandleGetServiceAsync)
            .WithName("GetPublicCatalogService")
            .WithDisplayName("Get Public Catalog Service")
            .WithSummary("Returns per-service metadata, visible advertised layers, and endpoint links for every enabled protocol.")
            .WithMetadata(new HttpMethodMetadata([HttpMethods.Get]))
            .Produces<ApiResponse<PublicCatalogItem>>(StatusCodes.Status200OK)
            .Produces<ApiResponse<object>>(StatusCodes.Status404NotFound);
    }

    internal static async Task<IResult> HandleSearchAsync(
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider)
    {
        ArgumentNullException.ThrowIfNull(context);
        ApplyResponseHeaders(context.Response.Headers);

        var accessMode = await ResolveAccessModeAsync(context).ConfigureAwait(false);
        if (IsAnonymousBlocked(context, accessMode))
        {
            return CreateNotFound();
        }

        var parsed = PublicCatalogQueryParser.Parse(ReadQueryParameters(context.Request.Query));
        if (!parsed.IsSuccess)
        {
            return CreateBadRequest(parsed.Error!);
        }

        var response = await ExecuteSearchAsync(context, graphProvider, (parsed.Query!, accessMode))
            .ConfigureAwait(false);
        return response.IsCatalogClosed
            ? CreateNotFound()
            : Results.Json(
                ApiResponse<PublicCatalogSearchResponse>.CreateSuccess(response),
                PublicCatalogJsonContext.Default.ApiResponsePublicCatalogSearchResponse,
                statusCode: StatusCodes.Status200OK);
    }

    private static async Task<PublicCatalogSearchResponse> ExecuteSearchAsync(
        HttpContext context,
        IMetadataV2GraphProvider graphProvider,
        (PublicCatalogQuery Query, PublicCatalogAccessMode AccessMode) input)
    {
        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var enabledProtocols = await ResolveEnabledProtocolsAsync(context).ConfigureAwait(false);
        var queryService = context.RequestServices.GetRequiredService<PublicCatalogQueryService>();

        return queryService.Search(new PublicCatalogSearchRequest
        {
            Snapshot = snapshot,
            Principal = context.User,
            BaseUrl = BaseUrlResolver.GetBaseUrl(context),
            Query = input.Query,
            TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
            EnabledServerProtocols = enabledProtocols,
            AccessMode = input.AccessMode,
        });
    }

    private static bool IsAnonymousBlocked(HttpContext context, PublicCatalogAccessMode accessMode)
        => accessMode == PublicCatalogAccessMode.ClosedForAnonymous
            && context.User.Identity?.IsAuthenticated != true;

    private static IResult CreateBadRequest(string error)
        => Results.Json(
            ApiResponse<object>.Failure(error),
            PublicCatalogJsonContext.Default.ApiResponseObject,
            statusCode: StatusCodes.Status400BadRequest);

    internal static async Task<IResult> HandleGetServiceAsync(
        string serviceId,
        HttpContext context,
        [FromServices] IMetadataV2GraphProvider graphProvider)
    {
        ArgumentNullException.ThrowIfNull(context);
        ApplyResponseHeaders(context.Response.Headers);

        var accessMode = await ResolveAccessModeAsync(context).ConfigureAwait(false);
        if (accessMode == PublicCatalogAccessMode.ClosedForAnonymous
            && context.User.Identity?.IsAuthenticated != true)
        {
            return CreateNotFound();
        }

        var snapshot = await graphProvider.GetCurrentAsync(context.RequestAborted).ConfigureAwait(false);
        var enabledProtocols = await ResolveEnabledProtocolsAsync(context).ConfigureAwait(false);
        var queryService = context.RequestServices.GetRequiredService<PublicCatalogQueryService>();

        var response = queryService.GetServiceDetail(new PublicCatalogServiceDetailRequest
        {
            Snapshot = snapshot,
            Principal = context.User,
            BaseUrl = BaseUrlResolver.GetBaseUrl(context),
            ServiceId = serviceId,
            TenantId = context.RequestServices.GetService<ITenantContext>()?.TenantId,
            EnabledServerProtocols = enabledProtocols,
            AccessMode = accessMode,
        });

        return response.IsCatalogClosed || response.Service is null
            ? CreateNotFound()
            : Results.Json(
                ApiResponse<PublicCatalogItem>.CreateSuccess(response.Service),
                PublicCatalogJsonContext.Default.ApiResponsePublicCatalogItem,
                statusCode: StatusCodes.Status200OK);
    }

    private static async Task<PublicCatalogAccessMode> ResolveAccessModeAsync(HttpContext context)
    {
        if (context.RequestServices.GetService<IRuntimeServerSettingsStore>() is not { } store)
        {
            return PublicCatalogAccessMode.Open;
        }

        var settings = await store.GetAsync(context.RequestAborted).ConfigureAwait(false);
        return settings is { PublicCatalogEnabled: false }
            ? PublicCatalogAccessMode.ClosedForAnonymous
            : PublicCatalogAccessMode.Open;
    }

    private static async Task<HashSet<string>?> ResolveEnabledProtocolsAsync(HttpContext context)
    {
        var configuration = context.RequestServices.GetService<IConfiguration>();
        var protocols = configuration is not null
            ? ResolveProtocolsFromModules(ProtocolProfile.ResolveEnabledModules(configuration))
            : null;

        if (context.RequestServices.GetService<ICapabilityManifestService>() is not { } manifestService)
        {
            return protocols;
        }

        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        var manifestRequest = new CapabilityManifestRequest(
            context.User,
            tenantContext?.TenantId,
            tenantContext?.Source ?? TenantContextSource.Anonymous,
            Environment: null,
            WorkspaceId: null,
            Authenticated: context.User.Identity?.IsAuthenticated == true);
        var manifest = await manifestService
            .GetManifestAsync(manifestRequest, context.RequestAborted)
            .ConfigureAwait(false);

        protocols ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ApplyManifestCapabilities(protocols, manifest.Capabilities);
        return protocols;
    }

    private static void ApplyManifestCapabilities(
        HashSet<string> protocols,
        Capabilities.Models.CapabilityManifestCapability[] capabilities)
    {
        var availableByProtocol = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var cap in capabilities)
        {
            if (!CapabilityToProtocol.TryGetValue(cap.Id, out var protocol))
            {
                continue;
            }

            availableByProtocol[protocol] = availableByProtocol.TryGetValue(protocol, out var existing)
                ? existing || cap.Available
                : cap.Available;
        }

        foreach (var (protocol, available) in availableByProtocol)
        {
            if (available)
            {
                protocols.Add(protocol);
            }
            else
            {
                protocols.Remove(protocol);
            }
        }
    }

    private static HashSet<string> ResolveProtocolsFromModules(IReadOnlySet<string> modules)
    {
        var protocols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (modules.Contains("geoservices"))
        {
            protocols.Add(ServiceProtocols.FeatureServer);
            protocols.Add(ServiceProtocols.MapServer);
            protocols.Add(ServiceProtocols.ImageServer);
            protocols.Add(ServiceProtocols.GPServer);
            protocols.Add(ServiceProtocols.VectorTileServer);
        }

        if (modules.Contains("ogc-api"))
        {
            protocols.Add(ServiceProtocols.OgcFeatures);
            protocols.Add(ServiceProtocols.OgcApiTiles);
            protocols.Add(ServiceProtocols.OgcApiMaps);
            protocols.Add(ServiceProtocols.OgcApiCoverages);
            protocols.Add(ServiceProtocols.OgcApiProcesses);
        }

        if (modules.Contains("ogc-classic"))
        {
            protocols.Add(ServiceProtocols.Wms);
            protocols.Add(ServiceProtocols.Wmts);
            protocols.Add(ServiceProtocols.Wfs20);
            protocols.Add(ServiceProtocols.Wcs);
        }

        if (modules.Contains("stac")) protocols.Add(ServiceProtocols.Stac);
        if (modules.Contains("odata")) protocols.Add(ServiceProtocols.OData);
        if (modules.Contains("sensorthings")) protocols.Add(ServiceProtocols.SensorThings);
        if (modules.Contains("grpc")) protocols.Add(ServiceProtocols.Grpc);
        return protocols;
    }

    private static Dictionary<string, IReadOnlyList<string>> ReadQueryParameters(IQueryCollection query)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(query.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query)
        {
            result[pair.Key] = pair.Value.Where(static v => v is not null).Select(static v => v!).ToArray();
        }

        return result;
    }

    private static void ApplyResponseHeaders(IHeaderDictionary headers)
    {
        headers[HeaderNames.CacheControl] = "private, no-store";
        headers[HeaderNames.Vary] = "Authorization, Cookie, X-API-Key";
    }

    private static IResult CreateNotFound()
        => Results.Json(
            ApiResponse<object>.Failure(NotFoundMessage),
            PublicCatalogJsonContext.Default.ApiResponseObject,
            statusCode: StatusCodes.Status404NotFound);
}

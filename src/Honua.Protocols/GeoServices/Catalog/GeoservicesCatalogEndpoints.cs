// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.Soap;
using Microsoft.OpenApi;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.GeoServices.Catalog;

internal static partial class GeoservicesCatalogEndpoints
{
    private const string JsonFormat = "json";
    private const string PrettyJsonFormat = "pjson";
    private const string JsonContentType = "application/json";
    private const string FeatureServerProtocolName = "FeatureServer";
    private const string MapServerProtocolName = "MapServer";
    private const string ImageServerProtocolName = "ImageServer";
    private const string GPServerProtocolName = "GPServer";
    private const string GeocodeServerProtocolName = "GeocodeServer";
    private const string SceneServerProtocolName = "SceneServer";
    private const string VectorTileServerProtocolName = "VectorTileServer";
    private const string Soap11ContentType = "text/xml; charset=utf-8";
    private const string Soap12ContentType = "application/soap+xml; charset=utf-8";
    private const string Soap11EnvelopeNamespace = "http://schemas.xmlsoap.org/soap/envelope/";
    private const string Soap12EnvelopeNamespace = "http://www.w3.org/2003/05/soap-envelope";
    private const int MaxSoapRequestCharacters = 1_048_576;
    private const string UnsupportedSoapNamespaceMessage = "Unsupported ArcGIS SOAP operation namespace.";
    private const string SoapMessageVersion = "esriArcGISVersion108";
    private const string SoapMessageFormat = "esriServiceCatalogMessageFormatSoap";

    public static IEndpointRouteBuilder MapGeoservicesCatalogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // the reference GSR server answers the site root, the /rest prefix, and the /arcgis web-adaptor
        // prefix by redirecting to the services directory. The desktop client's WCS layer probe is a
        // HEAD / that 404s when those paths are absent.
        // HEAD is rewritten to GET before matching, so a GET mapping also answers that HEAD probe.
        // Trailing-slash twins are not registered separately: they match the same candidate and
        // make the root ambiguous.
        var siteRootPaths = new[] { "/", "/rest", "/arcgis" };
        for (var index = 0; index < siteRootPaths.Length; index++)
        {
            endpoints.MapGet(siteRootPaths[index], HandleSiteRoot)
                .WithDisplayName($"GeoServices Site Root {siteRootPaths[index]}")
                .WithName($"GeoServicesSiteRoot{index}")
                .WithSummary("Redirect the ArcGIS site root to the services directory")
                .WithDescription("Returns the same redirect ArcGIS Server uses from the site root, /rest, and /arcgis to /rest/services.")
                .WithTags("GeoServices Catalog")
                .AllowAnonymous()
                .Produces(StatusCodes.Status302Found);
        }

        // Both roots answer GET or POST. GSR clients POST to /rest/info and /rest/services
        // during connection and token negotiation, and the GSR REST contract is that a
        // resource accepts either verb; a GET-only mapping answered those POSTs with a 404
        // envelope for a resource that plainly exists.
        endpoints.Map("/rest/services", HandleGetServicesDirectory)
            .WithDisplayName("GeoServices Services Directory")
            .WithName("GeoServicesServicesDirectory")
            .WithSummary("List available GeoServices endpoints")
            .WithDescription("Returns FeatureServer, MapServer, ImageServer, GPServer, VectorTileServer, and (Enterprise) SceneServer service directory entries.")
            .WithTags("GeoServices Catalog")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            .CacheOutput("ServiceDirectory")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<ServicesDirectoryResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest);

        // Built-in Utilities/PrintingTools node. A two-segment literal so it does not
        // collide with the single-segment service-name route below.
        endpoints.Map("/rest/services/Utilities/PrintingTools", HandleGetPrintingToolsServiceNode)
            .WithDisplayName("PrintingTools Service Node")
            .WithName("PrintingToolsServiceNode")
            .WithSummary("List the GPServer entry published for Utilities/PrintingTools")
            .WithDescription("Returns the folder-shaped catalog node for the built-in Utilities/PrintingTools GPServer.")
            .WithTags("GeoServices Catalog")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            .Produces<ServicesDirectoryResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest);

        // Some clients probe the parent directory before opening a service.
        endpoints.Map("/rest/services/{folderName}", HandleGetServiceFolder)
            .WithDisplayName("GeoServices Folder or Root Service")
            .WithName("GeoServicesServiceFolder")
            .WithSummary("List a folder or the facets of a root service")
            .WithTags("GeoServices Catalog")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            .Produces<ServicesDirectoryResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest);

        endpoints.Map("/rest/services/{folderName}/{serviceId}", HandleGetServiceFolder)
            .WithDisplayName("GeoServices Folder Service")
            .WithName("GeoServicesFolderService")
            .WithSummary("List the facets of a service in a folder")
            .WithTags("GeoServices Catalog")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            .Produces<ServicesDirectoryResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest);

        endpoints.Map("/rest/info", HandleGetRestInfo)
            .WithDisplayName("GeoServices REST Info")
            .WithName("GeoServicesRestInfo")
            .WithSummary("Get REST root metadata")
            .WithDescription("Returns root-level GeoServices metadata.")
            .WithTags("GeoServices Catalog")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get, HttpMethods.Post }))
            .Produces<RestInfoResponse>(StatusCodes.Status200OK, JsonContentType)
            .Produces(StatusCodes.Status400BadRequest);

        endpoints.MapPost("/services", HandlePostSoapCatalog)
            .WithDisplayName("ArcGIS SOAP Services Catalog")
            .WithName("GeoServicesSoapServicesCatalog")
            .WithSummary("Discover supported ArcGIS services through SOAP")
            .WithDescription("Implements the protocol-wide ArcGIS Server SOAP catalog using the same principal-filtered projection as the REST services directory.")
            .WithTags("GeoServices Catalog")
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                operation.RequestBody = new OpenApiRequestBody
                {
                    Required = true,
                    Content = new Dictionary<string, IOpenApiMediaType>
                    {
                        ["text/xml"] = new OpenApiMediaType(),
                        ["application/soap+xml"] = new OpenApiMediaType()
                    }
                };
                return Task.CompletedTask;
            })
            .Produces(StatusCodes.Status200OK, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status400BadRequest, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status401Unauthorized, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status403Forbidden, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status415UnsupportedMediaType, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .Produces(StatusCodes.Status503ServiceUnavailable, contentType: "text/xml", additionalContentTypes: ["application/soap+xml"])
            .AllowAnonymous()
            .WithMetadata(GeoServicesSoapProtocol.ApiKeyRefusal);

        endpoints.MapGet("/services", HandleGetSoapCatalogWsdl)
            .WithDisplayName("ArcGIS SOAP Services Catalog WSDL")
            .WithName("GeoServicesSoapServicesCatalogWsdl")
            .WithSummary("Get the ArcGIS SOAP services catalog WSDL")
            .WithDescription("Returns the SOAP 1.1 and SOAP 1.2 service-catalog contract for both the bare site-root form and the wsdl query flag.")
            .WithTags("GeoServices Catalog")
            .Produces(StatusCodes.Status200OK, contentType: "text/xml")
            .AllowAnonymous();

        return endpoints;
    }

    internal static IResult HandleSiteRoot(HttpContext context)
    {
        var pathBase = context.Request.PathBase.Value ?? string.Empty;
        // The bare /arcgis site-root alias keeps its canonical redirect. UsePathBase
        // consumes that entire path; a mounted /arcgis/ request retains the slash.
        // Preserve any external mount while removing only the consumed alias.
        if (!context.Request.Path.HasValue && pathBase.EndsWith("/arcgis", StringComparison.OrdinalIgnoreCase))
        {
            pathBase = pathBase[..^"/arcgis".Length];
        }

        return Results.Redirect($"{pathBase}/rest/services");
    }

    // An empty path advertises /arcgis, a base that already ends with /arcgis is unchanged, and any other path stays unchanged because the alias only strips a leading /arcgis.
    private static string WithConventionalInstancePath(string baseUrl)
    {
        if (string.IsNullOrEmpty(baseUrl))
        {
            return "/arcgis";
        }

        var trimmed = baseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/arcgis", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute))
        {
            var path = absolute.AbsolutePath;
            if (string.IsNullOrEmpty(path) || path == "/")
            {
                return trimmed + "/arcgis";
            }
        }

        return trimmed;
    }

    private static bool IsSupportedFormat(string? format)
        => string.IsNullOrWhiteSpace(format) ||
           string.Equals(format, JsonFormat, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(format, PrettyJsonFormat, StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedSoapContentType(string? contentType)
    {
        var mediaType = contentType?.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "text/xml", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/soap+xml", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record ServiceDirectoryProjection(
        IReadOnlyList<ServiceDirectoryEntry> Entries,
        IResult? AccessError,
        int? AccessStatusCode,
        bool AllImageServerProbesFailed)
    {
        public bool AnyImageServerProbeFailed { get; init; }
    }

    private sealed record ImageServerProbeCandidate(
        MetadataV2Service Service,
        IReadOnlyCollection<MetadataV2Object> VisibleResources);

    private sealed record ImageServerProbeResult(int? LayerId, bool AllLookupsFailed);

    private sealed class SoapCatalogAccessException(int statusCode) : Exception
    {
        public int StatusCode { get; } = statusCode;
    }
}

internal static partial class GeoservicesCatalogEndpointLogging
{
    [LoggerMessage(EventId = 9401, Level = LogLevel.Information,
        Message = "GeoServices services directory returned {ServiceCount} entries.")]
    public static partial void LogServicesDirectoryReturned(ILogger logger, int serviceCount);

    [LoggerMessage(EventId = 9402, Level = LogLevel.Warning,
        Message = "Failed to probe raster availability for service {ServiceName}.")]
    public static partial void LogRasterProbeFailed(ILogger logger, string serviceName, Exception exception);

    [LoggerMessage(EventId = 9403, Level = LogLevel.Error,
        Message = "ArcGIS SOAP services catalog operation {Operation} failed.")]
    public static partial void LogSoapCatalogOperationFailed(ILogger logger, string operation, Exception exception);

    [LoggerMessage(EventId = 9404, Level = LogLevel.Warning,
        Message = "Failed to project the configured geocoder into the services catalog.")]
    public static partial void LogGeocodeProjectionFailed(ILogger logger, Exception exception);
}

internal sealed class GeoservicesCatalogLog
{
}

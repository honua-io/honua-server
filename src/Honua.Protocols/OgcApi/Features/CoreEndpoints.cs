// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Honua.Infrastructure.SharedCaching;

namespace Honua.Protocols.Ogc.Api.Features;

internal static class CoreEndpoints
{
    private const string GmlApplicationSchema = """
<?xml version="1.0" encoding="UTF-8"?>
<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"
           xmlns:gml="http://www.opengis.net/gml/3.2"
           xmlns:app="https://honua.io/gml/ogcapi-features/1.0"
           targetNamespace="https://honua.io/gml/ogcapi-features/1.0"
           elementFormDefault="qualified"
           attributeFormDefault="unqualified"
           version="1.0">
  <xs:import namespace="http://www.opengis.net/gml/3.2"
             schemaLocation="http://schemas.opengis.net/gml/3.2.1/gml.xsd" />
  <xs:element name="Feature" type="app:FeatureType" substitutionGroup="gml:AbstractFeature" />
  <xs:complexType name="FeatureType">
    <xs:complexContent>
      <xs:extension base="gml:AbstractFeatureType">
        <xs:sequence>
          <xs:element name="geometry" type="gml:GeometryPropertyType" minOccurs="0" maxOccurs="1" />
          <xs:element name="property" type="app:PropertyType" minOccurs="0" maxOccurs="unbounded" nillable="true" />
        </xs:sequence>
      </xs:extension>
    </xs:complexContent>
  </xs:complexType>
  <xs:complexType name="PropertyType" mixed="true">
    <xs:attribute name="name" type="xs:string" use="required" />
  </xs:complexType>
</xs:schema>
""";

    public static IEndpointRouteBuilder MapCoreEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/ogc/features", HandleGetLandingPage)
            .WithDisplayName("OGC API Features Landing Page")
            .WithName("OgcLandingPage")
            .WithSummary("Get OGC API Features landing page")
            .WithDescription("The landing page provides links to the API definition and other resources")
            .WithTags("OGC API Features")
            .CacheOutput("OgcLandingPage")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<LandingPage>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(404);

        endpoints.MapGet("/ogc/features/conformance", HandleGetConformance)
            .WithDisplayName("OGC API Features Conformance")
            .WithName("OgcConformance")
            .WithSummary("Get OGC API Features conformance declaration")
            .WithDescription("Conformance classes that this API conforms to")
            .WithTags("OGC API Features")
            .CacheOutput("OgcConformance")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<ConformanceDeclaration>(200, MediaTypes.Json)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(404);

        MapApiDefinitionEndpoints(endpoints);

        _ = endpoints.MapGet(OgcFeaturesUtilities.GmlApplicationSchemaPath, HandleGetGmlApplicationSchema)
            .WithDisplayName("OGC API Features GML Application Schema")
            .WithName("OgcFeaturesGmlApplicationSchema")
            .WithSummary("Get the GML application schema for OGC API Features GML responses")
            .WithDescription("The schema declares Honua's feature member and property elements used by GML feature collection responses.")
            .WithTags("OGC API Features")
            .CacheOutput("OgcGmlApplicationSchema")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<string>(200, "application/xml");

        return endpoints;
    }

    private static void MapApiDefinitionEndpoints(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/openapi.json", HandleGetOpenApiSpec)
            .WithDisplayName("OGC API Features OpenAPI Specification")
            .WithName("OpenApiSpec")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API Features")
            .WithDescription("The OpenAPI specification describes all available endpoints and their parameters")
            .WithTags("OGC API Features")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .CacheOutput("OgcOpenApi")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<object>(200, MediaTypes.OpenApi)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(404);

        // OGC clients commonly expect the API definition at /ogc/features/api
        endpoints.MapGet("/ogc/features/api", HandleGetOpenApiSpec)
            .WithDisplayName("OGC API Features API Definition")
            .WithName("OgcApiDefinition")
            .WithSummary("Get OpenAPI 3.0 specification for OGC API Features")
            .WithDescription("Alias for the OpenAPI specification at /openapi.json")
            .WithTags("OGC API Features")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .CacheOutput("OgcOpenApi")
            .WithSharedCacheClass(ResponseCacheClass.MetadataDocument)
            .Produces<object>(200, MediaTypes.OpenApi)
            .Produces<string>(200, MediaTypes.Html)
            .Produces(404);
    }

    private static IResult HandleGetGmlApplicationSchema()
        => Results.Text(GmlApplicationSchema, "application/xml");

    private static IResult HandleGetLandingPage(
        HttpContext context,
        string? f,
        [FromServices] IConfiguration configuration,
        [FromServices] ILogger<OgcFeaturesEndpoints.OgcFeaturesEndpointsLog> logger)
    {
        OgcFeaturesLog.LandingPageRequested(logger);

        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context,
                f,
                OgcFeaturesUtilities.AllowedQueryParameters.Metadata,
                out var outputFormat,
                out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var basePath = $"{baseUrl}/ogc/features";

        var links = OgcCoreMetadataUtilities.BuildLandingPageLinks(context, basePath, outputFormat);

        // API definition
        links.Add(Link.Create(
            href: $"{baseUrl}/openapi.json",
            rel: RelationTypes.ServiceDesc,
            type: MediaTypes.OpenApi,
            title: "API definition"));

        var serveApiDocs = configuration.GetValue(
            "ServeApiDocs",
            configuration.GetValue("HONUA_SERVE_API_DOCS", false));
        links.Add(Link.Create(
            href: serveApiDocs ? $"{baseUrl}/docs" : $"{basePath}/api?f=html",
            rel: RelationTypes.ServiceDoc,
            type: MediaTypes.Html,
            title: "API documentation"));

        // Conformance declaration
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/conformance",
            rel: RelationTypes.Conformance,
            type: MediaTypes.Json,
            title: "Conformance declaration"));

        // Collections
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/features/collections",
            rel: RelationTypes.Data,
            type: MediaTypes.Json,
            title: "Feature collections"));

        // Dataset map representation
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/maps/map",
            rel: RelationTypes.Map,
            type: "image/png",
            title: "Dataset map"));

        // Dataset tilesets list: map (PNG) tiles, so tilesets-map. Per-collection vector
        // tilesets are linked from each collection with tilesets-vector.
        links.Add(Link.Create(
            href: $"{baseUrl}/ogc/tiles/tiles",
            rel: RelationTypes.TilesetsMap,
            type: MediaTypes.Json,
            title: "Dataset map tilesets"));

        var landingPage = new LandingPage
        {
            Title = "Honua OGC API Features",
            Description = "OGC API Features implementation for geospatial data access",
            Supports3d = false,
            Links = links.ToImmutable()
        };

        OgcFeaturesLog.LandingPageReturned(logger);
        return OgcCommonUtilities.FormatMetadataResponse(landingPage, OgcJsonContext.Default.LandingPage, outputFormat, "Landing page");
    }

    private static IResult HandleGetConformance(
        HttpContext context,
        string? f,
        [FromServices] ILogger<OgcFeaturesEndpoints.OgcFeaturesEndpointsLog> logger)
    {
        OgcFeaturesLog.ConformanceRequested(logger);

        if (!OgcCoreMetadataUtilities.TryPrepareMetadataResponse(
                context,
                f,
                OgcFeaturesUtilities.AllowedQueryParameters.Metadata,
                out var outputFormat,
                out var errorResult))
        {
            return errorResult!;
        }

        var baseUrl = BaseUrlResolver.GetBaseUrl(context);

        var conformance = new ConformanceDeclaration
        {
            ConformsTo = ImmutableArray.Create(
                // OGC API Features Part 1 - Core
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/core",
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/oas30",
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/html",
                "http://www.opengis.net/spec/ogcapi-features-1/1.0/conf/geojson",

                // OGC API Features Part 2 - CRS by Reference. The ETS
                // ogcapi-features-1.0 run by cite-evidence-report.yml executes
                // the complete Part 2 class against the candidate image once it
                // is declared, and the evidence bundle fails on any skipped test.
                "http://www.opengis.net/spec/ogcapi-features-2/1.0/conf/crs",

                // Part 3 discovery enables desktop clients to push filters into
                // the shared CQL2 pipeline instead of downloading entire layers.
                "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/queryables",
                "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/filter",
                "http://www.opengis.net/spec/ogcapi-features-3/1.0/conf/features-filter",
                "http://www.opengis.net/spec/cql2/1.0/conf/basic-cql2",
                "http://www.opengis.net/spec/cql2/1.0/conf/cql2-text",
                "http://www.opengis.net/spec/cql2/1.0/conf/cql2-json",
                "http://www.opengis.net/spec/cql2/1.0/conf/basic-spatial-functions",
                "http://www.opengis.net/spec/cql2/1.0/conf/basic-spatial-functions-plus",
                "http://www.opengis.net/spec/cql2/1.0/conf/spatial-functions",

                // Part 4 transactions are served (create, replace, update, delete).
                // Clients that read /conformance will not attempt them unless these
                // classes are declared.
                "http://www.opengis.net/spec/ogcapi-features-4/1.0/conf/create-replace-delete",
                "http://www.opengis.net/spec/ogcapi-features-4/1.0/conf/update"

            // The temporal, array, property-property and case-insensitive CQL2 classes remain
            // unadvertised until each has class evidence.
            ).AddRange(OgcConformanceUris.Common)
              .AddRange(OgcConformanceUris.VendorExtensions),
            Links = OgcCoreMetadataUtilities.BuildConformanceLinks(
                context,
                $"{baseUrl}/ogc/features/conformance",
                outputFormat)
        };

        OgcFeaturesLog.ConformanceReturned(logger, conformance.ConformsTo.Length);
        return OgcCommonUtilities.FormatMetadataResponse(conformance, OgcJsonContext.Default.ConformanceDeclaration, outputFormat, "Conformance");
    }

    private static async Task<IResult> HandleGetOpenApiSpec(
        HttpContext context,
        string? f,
        [FromServices] IWebHostEnvironment environment)
    {
        // Fallback: serve minimal spec if file not found
        const string fallbackSpec = """
        {
          "openapi": "3.0.3",
          "info": {
            "title": "Honua OGC API Features",
            "description": "OGC API Features implementation for geospatial data access",
            "version": "1.0.0"
          },
          "paths": {}
        }
        """;
        var asPage = string.Equals(f, "html", StringComparison.OrdinalIgnoreCase);
        var definition = await OgcCoreMetadataUtilities.GetOpenApiSpecAsync(
            context,
            asPage ? "json" : f,
            environment,
            OgcFeaturesUtilities.AllowedQueryParameters.OpenApi,
            "openapi.json",
            fallbackSpec);
        return asPage && definition is ContentHttpResult { ResponseContent: { } json }
            ? Results.Text(ApiDefinitionPage.Build(json), MediaTypes.Html)
            : definition;
    }
}

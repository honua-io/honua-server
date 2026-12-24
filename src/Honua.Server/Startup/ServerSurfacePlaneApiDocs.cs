// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Capabilities;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Middleware;
using Scalar.AspNetCore;

namespace Honua.Server.Startup;

internal static class ServerSurfacePlaneApiDocs
{
    public static void MapHonuaApiDocs(
        this WebApplication app,
        ServerSurfacePlaneSelection surfacePlane)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(surfacePlane);

        var protocolsOverviewJson = BuildProtocolsOverviewJson(surfacePlane);
        app.MapGet(
                "/docs/protocols.openapi.json",
                () => Results.Text(protocolsOverviewJson, "application/json; charset=utf-8"))
            .AllowAnonymous()
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance);

        app.MapScalarApiReference("/docs", options =>
        {
            options
                .WithTitle("Honua API Explorer")
                .WithTheme(ScalarTheme.BluePlanet)
                .AddDocument("overview", "All protocols", "/docs/protocols.openapi.json", isDefault: true);

            if (surfacePlane.IncludesPublic)
            {
                AddPublicProtocolDocuments(options, app.Configuration);
            }

            if (surfacePlane.IncludesAdmin)
            {
                options.AddDocument("admin", "Admin API", "/api/v1/admin/openapi.json");
            }
        }).WithMetadata(TenantIndependentControlPlaneMetadata.Instance);
    }

    private static void AddPublicProtocolDocuments(ScalarOptions options, IConfiguration configuration)
    {
        if (ProtocolProfile.IsModuleEnabled(configuration, "ogc-api"))
        {
            options
                .AddDocument("features", "OGC API Features", "/openapi.json")
                .AddDocument("coverages", "OGC API Coverages", "/ogc/coverages/openapi.json")
                .AddDocument("tiles", "OGC API Tiles", "/ogc/tiles/openapi.json")
                .AddDocument("maps", "OGC API Maps", "/ogc/maps/openapi.json")
                .AddDocument("styles", "OGC API Styles", "/ogc/styles/openapi.json")
                .AddDocument("processes", "OGC API Processes", "/ogc/processes/openapi.json")
                .AddDocument("records", "OGC API Records", "/ogc/records/openapi.json");
        }

        if (ProtocolProfile.IsModuleEnabled(configuration, "ogc-api")
            && CapabilityFlagOptions.IsExperimentalEnabled(configuration, "serve.ogc-api-edr"))
        {
            options.AddDocument("edr", "OGC API EDR (Preview)", "/edr/openapi.json");
        }

        if (ProtocolProfile.IsModuleEnabled(configuration, "stac"))
        {
            options.AddDocument("stac", "STAC API", "/stac/openapi.json");
        }
    }

    private const string PublicPlaneOverviewDescription = """
        # Honua public surface

        This instance serves the **Public** surface plane (public geospatial protocols, tiles, styles, and published content). Admin, Console, MCP, and SCIM routes are not registered on this plane.
        """;

    private const string AdminPlaneOverviewDescription = """
        # Honua admin surface

        This instance serves the **Admin** surface plane (Admin API, Console APIs, MCP, SCIM, and operator sign-in). Public geospatial protocol routes are not registered on this plane.
        """;

    private const string AllProtocolsOverviewDescription = """
        # Honua speaks many protocols

        Honua serves **one dataset through many open geospatial protocols** — use the one your client already speaks. This reference documents the protocols that publish an **OpenAPI** description; the standards below describe themselves through their **own** discovery documents (by design — they are spec-compliant), so each links out to its native endpoint.

        ## Explore in this reference (OpenAPI)
        Use the document switcher (top-left) to open any of these:
        - **OGC API — Features**, **Tiles**, **Maps**, **Coverages**, **Styles**, **Processes**, **Records**, and **EDR** where that Preview surface is enabled
        - **STAC API**
        - **Admin API**

        ## Also supported — standards-native discovery
        Fully supported; each describes itself through its own standard endpoint:
        - **GeoServices REST** — FeatureServer · MapServer · ImageServer · GeocodeServer · GPServer → [`/rest/services`](/rest/services?f=json)
        - **OData v4** → [`/odata/$metadata`](/odata/$metadata)
        - **OGC WFS 2.0** → [`GetCapabilities`](/wfs?service=WFS&request=GetCapabilities)
        - **OGC WMS** → [`GetCapabilities`](/wms?service=WMS&request=GetCapabilities)
        - **OGC WMTS** → [`GetCapabilities`](/wmts?service=WMTS&request=GetCapabilities)

        Plus **MapLibre-native** vector/raster/GeoJSON sources composed client-side by the Honua SDK.

        > This is the full protocol surface. The document switcher only lists the OpenAPI-described protocols; the standards above are reached through their own discovery documents.
        """;

    private static string BuildProtocolsOverviewJson(ServerSurfacePlaneSelection surfacePlane)
    {
        var description = surfacePlane.Plane switch
        {
            ServerSurfacePlane.Public => PublicPlaneOverviewDescription,
            ServerSurfacePlane.Admin => AdminPlaneOverviewDescription,
            _ => AllProtocolsOverviewDescription
        };

        var encodedDescription = JsonEncodedText.Encode(description).ToString();
        return $$$"""
            {"openapi":"3.0.3","info":{"title":"Honua — supported protocols","version":"1.0.0","description":"{{{encodedDescription}}}"},"paths":{}}
            """;
    }
}

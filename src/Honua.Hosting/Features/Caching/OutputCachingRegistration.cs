// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Configuration;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.SharedCaching;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Caching;

internal static class OutputCachingRegistration
{
    // Configure output caching for metadata endpoints
    internal static void ConfigureOutputCaching(IServiceCollection services, IConfiguration configuration)
    {
        var ttl = new OutputCacheTtlOptions();
        configuration.GetSection(OutputCacheTtlOptions.SectionName).Bind(ttl);
        OutputCacheTtlValidation.EnsureValid(ttl);
        services.AddSingleton(Options.Create(ttl));

        // Test isolation: the integration suite drives one process-wide, schema-routed
        // server (and several isolated per-fixture hosts) where every test selects its data
        // partition via the X-Honua-Test-Schema header rather than a tenant identifier. The
        // output cache keys on tenant (always "<none>" in tests), format, and route values —
        // NOT the schema header — so cacheable metadata responses such as the GeoServices
        // service directory (GET /rest/services) bleed across tests and across license-tier
        // fixtures: the first response cached for a given (tenant, f) is replayed to peers
        // running under a different schema/edition. When test schema headers are enabled we
        // therefore fold the header into the base cache key so the per-test isolation boundary
        // also scopes the output cache. The flag is never set in production, so production
        // cache keys are unchanged.
        var varyOutputCacheByTestSchema =
            configuration.GetValue<bool>("HONUA_TEST_SCHEMA_HEADERS");

        services.AddOutputCache(options =>
        {
            // Handlers match identifiers and build links from the path as the client typed it.
            options.UseCaseSensitivePaths = true;

            // Add dynamic tags and restrict caching to anonymous requests only.
            //
            // excludeDefaultPolicy: the base policy applies to EVERY matched
            // endpoint, so composing the framework default into it turns the whole
            // anonymous GET surface into a 60 s URL-keyed cache whether or not the
            // route asked for one. That contradicts the repository's caching rule
            // (exact response caching is opt-in) and the note at the end of this
            // method, and it is how a response that is not a pure function of its
            // cache key — one that varies by a request header, or that issues a
            // credential — ends up stored. Excluding it makes caching opt-in again:
            // every named policy below is built with the framework default of its
            // own, and `CacheOutput(...)` on a route still enables caching, so the
            // intended metadata/tile/style caching is unchanged.
            options.AddBasePolicy(policy =>
            {
                policy.AddPolicy<RouteTagOutputCachePolicy>();
                policy.AddPolicy<AnonymousOnlyOutputCachePolicy>();
                policy.AddPolicy<RequireAnonymousGrantOutputCachePolicy>();
                policy.AddPolicy<CapOutputCacheLifetimeAtCdnLifetimePolicy>();
                // Safe by construction rather than by opt-out discipline: a request
                // carrying an application-defined credential, and a response the
                // handler marked no-store, are both excluded from the shared cache
                // for every route, not only the routes that remembered to say so.
                policy.AddPolicy<BypassOutputCacheOnCredentialedRequestPolicy>();
                policy.AddPolicy<BypassOutputCacheOnNoStoreResponsePolicy>();
                // A GeoServices error envelope travels as HTTP 200, so the status-code rule
                // alone would store it and replay a transient fault for the TTL.
                // Deliberately cached tile refusals are re-admitted by TileOutcomeOutputCachePolicy.
                policy.AddPolicy<BypassOutputCacheOnErrorEnvelopePolicy>();
                // A cached HEAD entry replays with Content-Length: 0 (the framework stamps the
                // cached body length), which makes GDAL /vsicurl and other range-aware clients
                // treat the resource as empty on the second probe. HEAD never touches the cache.
                policy.AddPolicy<BypassOutputCacheOnHeadRequestPolicy>();
                // Output caching never produces 206/Content-Range. Once an unranged GET has
                // warmed an artifact's entry, every ranged GET within the TTL would be answered
                // from cache as a whole-body 200 - GDAL /vsicurl, PMTiles and COG readers then
                // download the entire object per read. Range requests skip lookup and storage.
                policy.AddPolicy<BypassOutputCacheOnRangeRequestPolicy>();
                policy.VaryByValue(static context => ResolveTenantOutputCacheKey(context));
                // A named policy's SetVaryByQuery list can only add to this: handlers read and echo
                // parameters no list names, so every entry answers one exact query string.
                policy.VaryByValue(static context => ResolveQueryOutputCacheKey(context));
                // Response headers differ for requests a shared cache must not answer.
                policy.VaryByValue(static context => ResolveAnonymityOutputCacheKey(context));
                policy.VaryByValue(static context => ResolveContentCodingOutputCacheKey(context));
                // Metadata responses (service directory, capabilities, collections, STAC,
                // tiles, styles) are filtered by the process-wide license edition and
                // entitlements, but the cache key otherwise only varies by route + tenant +
                // f/Accept. Without an edition fingerprint, anonymous metadata requests that
                // differ only by license tier collide for the TTL — a cross-tier (and, in
                // multi-tenant-per-process deployments, cross-tenant) disclosure and the
                // root cause of the service-directory cache flake. Add a license
                // fingerprint so tiers never share a cache entry.
                policy.VaryByValue(static context => ResolveLicenseOutputCacheKey(context));

                if (varyOutputCacheByTestSchema)
                {
                    policy.VaryByValue(static context => ResolveTestSchemaOutputCacheKey(context));
                }

                policy.AddPolicy<OutputCacheStatusPolicy>();
            }, excludeDefaultPolicy: true);

            // Service metadata caching policy
            options.AddPolicy("ServiceMetadata", policy =>
            {
                policy.Expire(ttl.ServiceMetadata);
                policy.SetVaryByRouteValue("serviceId");
                policy.SetVaryByQuery("f"); // Support for format parameter if used
                policy.Tag("service-metadata", "metadata");
            });

            // Content publication public route reads. The anonymous-only base
            // policy applies; ContentPublishedRouteCachePolicy disables caching for
            // link/embed reads and tags responses for invalidation on route pointer or
            // policy changes.
            options.AddPolicy("ContentPublishedRoute", policy =>
            {
                policy.Expire(ttl.LayerMetadata);
                policy.SetVaryByRouteValue("routeSlug");
                policy.SetVaryByQuery("version", "expand");
                policy.SetVaryByHeader("Accept");
                policy.AddPolicy<ContentPublishedRouteCachePolicy>();
            });

            // MapServer legend caching policy
            options.AddPolicy("MapServerLegend", policy =>
            {
                policy.Expire(ttl.ServiceMetadata);
                policy.SetVaryByRouteValue("serviceId");
                policy.SetVaryByQuery("f", "size", "dynamicLayers");
                policy.Tag("service-metadata", "metadata");
            });

            // MapServer tile caching policy
            options.AddPolicy("MapServerTile", policy =>
            {
                policy.Expire(ttl.ServiceMetadata);
                policy.SetVaryByRouteValue("serviceId", "z", "y", "x");
                policy.Tag("service-metadata", "tiles");
            });

            // GeoServices service directory caching policy
            options.AddPolicy("ServiceDirectory", policy =>
            {
                policy.Expire(ttl.ServiceDirectory);
                policy.SetVaryByQuery("f");
                policy.Tag("service-directory", "metadata");
            });

            // Layer metadata caching policy
            options.AddPolicy("LayerMetadata", policy =>
            {
                policy.Expire(ttl.LayerMetadata);
                policy.SetVaryByRouteValue("serviceId", "layerId");
                policy.SetVaryByQuery("f"); // Support for format parameter if used
                policy.Tag("layer-metadata", "metadata");
            });

            // OGC API Features landing page caching policy
            options.AddPolicy("OgcLandingPage", policy =>
            {
                policy.Expire(ttl.OgcLandingPage);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-metadata", "metadata");
            });

            // OGC API Features conformance caching policy
            options.AddPolicy("OgcConformance", policy =>
            {
                policy.Expire(ttl.OgcConformance);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-metadata", "metadata");
            });

            // OGC API Features collections list caching policy
            options.AddPolicy("OgcCollections", policy =>
            {
                policy.Expire(ttl.OgcCollections);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-metadata", "metadata");
            });

            // OGC API Features single collection caching policy
            options.AddPolicy("OgcCollection", policy =>
            {
                policy.Expire(ttl.OgcCollection);
                policy.SetVaryByRouteValue("collectionId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-metadata", "metadata");
            });

            options.AddPolicy("OgcOpenApi", policy =>
            {
                policy.Expire(ttl.OgcOpenApi);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-metadata", "metadata");
            });

            options.AddPolicy("OgcGmlApplicationSchema", policy =>
            {
                policy.Expire(ttl.OgcOpenApi);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-metadata", "metadata");
            });

            // OGC API Tiles landing page caching policy
            options.AddPolicy("OgcTilesLandingPage", policy =>
            {
                policy.Expire(ttl.OgcTilesLandingPage);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles conformance caching policy
            options.AddPolicy("OgcTilesConformance", policy =>
            {
                policy.Expire(ttl.OgcTilesConformance);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Maps conformance caching policy
            options.AddPolicy("OgcMapsLandingPage", policy =>
            {
                policy.Expire(ttl.OgcMapsLandingPage);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-maps", "metadata");
            });

            options.AddPolicy("OgcMapsConformance", policy =>
            {
                policy.Expire(ttl.OgcMapsConformance);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-maps", "metadata");
            });

            options.AddPolicy("OgcMapsOpenApi", policy =>
            {
                policy.Expire(ttl.OgcMapsOpenApi);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-maps", "metadata");
            });

            // OGC API Styles caching policies (ADR-0048). Styles map to finite
            // styleId/encoding/format keys, so output caching is appropriate.
            options.AddPolicy("OgcStylesList", policy =>
            {
                policy.Expire(ttl.OgcStylesList);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-styles", "metadata");
            });

            options.AddPolicy("OgcStylesConformance", policy =>
            {
                policy.Expire(ttl.OgcStylesConformance);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-styles", "metadata");
            });

            options.AddPolicy("OgcStylesOpenApi", policy =>
            {
                policy.Expire(ttl.OgcStylesOpenApi);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-styles", "metadata");
            });

            options.AddPolicy("OgcStylesStylesheet", policy =>
            {
                policy.Expire(ttl.OgcStylesStylesheet);
                // Vary by every behavior-changing input: the style identifier and the
                // negotiated encoding (Accept selects MapLibre vs SLD 1.0/1.1).
                policy.SetVaryByRouteValue("styleId");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-styles");
            });

            options.AddPolicy("OgcStylesMetadata", policy =>
            {
                policy.Expire(ttl.OgcStylesMetadata);
                policy.SetVaryByRouteValue("styleId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-styles", "metadata");
            });

            options.AddPolicy("OgcCoveragesLandingPage", policy =>
            {
                policy.Expire(ttl.OgcCoveragesLandingPage);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-coverages", "metadata");
            });

            options.AddPolicy("OgcCoveragesConformance", policy =>
            {
                policy.Expire(ttl.OgcCoveragesConformance);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-coverages", "metadata");
            });

            options.AddPolicy("OgcCoveragesOpenApi", policy =>
            {
                policy.Expire(ttl.OgcCoveragesOpenApi);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-coverages", "metadata");
            });

            // OGC API Tiles OpenAPI caching policy
            options.AddPolicy("OgcTilesOpenApi", policy =>
            {
                policy.Expire(ttl.OgcTilesOpenApi);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles collections list caching policy
            options.AddPolicy("OgcTilesCollections", policy =>
            {
                policy.Expire(ttl.OgcTilesCollections);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles single collection caching policy
            options.AddPolicy("OgcTilesCollection", policy =>
            {
                policy.Expire(ttl.OgcTilesCollection);
                policy.SetVaryByRouteValue("collectionId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles tile matrix sets list caching policy
            options.AddPolicy("OgcTilesTileMatrixSets", policy =>
            {
                policy.Expire(ttl.OgcTilesTileMatrixSets);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles tile matrix set caching policy
            options.AddPolicy("OgcTilesTileMatrixSet", policy =>
            {
                policy.Expire(ttl.OgcTilesTileMatrixSet);
                policy.SetVaryByRouteValue("tileMatrixSetId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles tilesets list caching policy
            options.AddPolicy("OgcTilesTilesets", policy =>
            {
                policy.Expire(ttl.OgcTilesTilesets);
                policy.SetVaryByQuery("f", "collections");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles dataset tileset metadata caching policy
            options.AddPolicy("OgcTilesDatasetTileset", policy =>
            {
                policy.Expire(ttl.OgcTilesDatasetTileset);
                policy.SetVaryByRouteValue("tileMatrixSetId");
                policy.SetVaryByQuery("f", "collections");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles collection tilesets list caching policy
            options.AddPolicy("OgcTilesCollectionTilesets", policy =>
            {
                policy.Expire(ttl.OgcTilesCollectionTilesets);
                policy.SetVaryByRouteValue("collectionId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles collection tileset metadata caching policy
            options.AddPolicy("OgcTilesCollectionTileset", policy =>
            {
                policy.Expire(ttl.OgcTilesCollectionTileset);
                policy.SetVaryByRouteValue("collectionId", "tileMatrixSetId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "metadata");
            });

            // OGC API Tiles dataset tile caching policy
            options.AddPolicy("OgcTilesDatasetTile", policy =>
            {
                policy.VaryByValue(ResolveTileSizeOutputCacheKey);
                policy.AddPolicy<TileOutcomeOutputCachePolicy>();
                policy.Expire(ttl.OgcTilesDatasetTile);
                policy.SetVaryByRouteValue("tileMatrixSetId", "tileMatrix", "tileRow", "tileCol");
                policy.SetVaryByQuery("f", "style", "datetime", "subset", "crs", "subset-crs", "collections");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "tiles");
            });

            // OGC API Tiles tile caching policy
            options.AddPolicy("OgcTilesTile", policy =>
            {
                policy.VaryByValue(ResolveTileSizeOutputCacheKey);
                policy.AddPolicy<TileOutcomeOutputCachePolicy>();
                policy.Expire(ttl.OgcTilesTile);
                policy.SetVaryByRouteValue("collectionId", "tileMatrixSetId", "tileMatrix", "tileRow", "tileCol");
                policy.SetVaryByQuery("f", "style", "datetime", "subset", "crs", "subset-crs");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-tiles", "tiles");
            });

            // MVT tile caching policy
            options.AddPolicy("MvtTile", policy =>
            {
                policy.VaryByValue(ResolveTileSizeOutputCacheKey);
                policy.AddPolicy<TileOutcomeOutputCachePolicy>();
                policy.Expire(ttl.MvtTile);
                policy.SetVaryByRouteValue("layerId", "z", "x", "y");
                // `where` for attribute filtering; `time` for the temporal-animation
                // contract so /tiles/...mvt?time=A,B does not collide with the
                // unfiltered or other-range cache entries; the tile generation so a
                // newly advertised generation is rendered rather than replayed.
                policy.SetVaryByQuery("where", "time", "style", TileGeneration.QueryParameter);
                policy.Tag("mvt-tiles", "tiles");
            });

            // H3 MVT tile caching policy — same TTL as standard tiles but also
            // varies by resolution since different resolutions produce different cells
            options.AddPolicy("H3MvtTile", policy =>
            {
                policy.VaryByValue(ResolveTileSizeOutputCacheKey);
                policy.AddPolicy<TileOutcomeOutputCachePolicy>();
                policy.Expire(ttl.MvtTile);
                policy.SetVaryByRouteValue("layerId", "z", "x", "y");
                policy.SetVaryByQuery("where", "resolution");
                policy.Tag("mvt-tiles", "tiles", "h3");
            });

            // TileJSON metadata caching policy
            options.AddPolicy("TileJson", policy =>
            {
                policy.Expire(ttl.TileJson);
                policy.SetVaryByRouteValue("layerId");
                policy.Tag("mvt-tiles", "metadata");
            });

            ConfigureTerrainCaching(options, ttl);
            AddMapServerQueryDomainsPolicy(options, ttl);

            // Hosted 3D Tiles tileset.json metadata caching policy.
            // Range requests bypass output cache so the static-file pipeline
            // can return 206 Partial Content directly. Responses marked
            // Cache-Control: no-store (per-scene cachePolicy.noStore) are
            // suppressed at storage time so the cache cannot outlive the
            // dataset's no-store directive. Requests carrying a scene
            // access envelope token (?token= or X-Honua-Token) also bypass
            // the cache: the token authorizes a specific principal for a
            // short window, and caching by URL alone would either store
            // unique entries per token or replay an authorized payload to
            // a later anonymous client.
            options.AddPolicy("SceneTilesetMetadata", policy =>
            {
                policy.Expire(ttl.SceneTilesetMetadata);
                policy.SetVaryByRouteValue("sceneId");
                policy.SetVaryByHost(false);
                policy.AddPolicy<IgnoreRequestHostOutputCachePolicy>();
                policy.AddPolicy<BypassOutputCacheOnRangeRequestPolicy>();
                policy.AddPolicy<BypassOutputCacheOnNoStoreResponsePolicy>();
                policy.AddPolicy<BypassOutputCacheOnSceneAccessTokenPolicy>();
                policy.Tag("scene", "metadata");
            });

            // Hosted 3D Tiles tile/binary/texture asset caching policy.
            // Range requests bypass output cache so the static-file pipeline
            // can return 206 Partial Content directly. Per-scene no-store
            // responses are suppressed at storage time, mirroring the
            // metadata policy. Requests carrying a scene access envelope
            // token (?token= or X-Honua-Token) also bypass the cache.
            options.AddPolicy("SceneTileAsset", policy =>
            {
                policy.Expire(ttl.SceneTileAsset);
                policy.SetVaryByRouteValue("sceneId", "assetPath");
                policy.SetVaryByHost(false);
                policy.AddPolicy<IgnoreRequestHostOutputCachePolicy>();
                policy.AddPolicy<BypassOutputCacheOnRangeRequestPolicy>();
                policy.AddPolicy<BypassOutputCacheOnNoStoreResponsePolicy>();
                policy.AddPolicy<BypassOutputCacheOnSceneAccessTokenPolicy>();
                policy.Tag("scene", "tiles");
            });

            // Layer style caching policy.  Theme variants share the cache tag so
            // a layer style invalidation flushes both canonical and themed entries.
            options.AddPolicy("LayerStyle", policy =>
            {
                policy.Expire(ttl.LayerStyle);
                policy.SetVaryByRouteValue("publicationId");
                policy.SetVaryByQuery("theme");
                policy.Tag("layer-styles", "metadata");
            });

            // Image Server service metadata caching policy
            options.AddPolicy("ImageServerMetadata", policy =>
            {
                policy.Expire(ttl.ImageServerMetadata);
                policy.SetVaryByRouteValue("id");
                policy.SetVaryByQuery("f");
                policy.Tag("layer-metadata", "metadata");
                policy.AddPolicy<BypassOutputCacheOnNoStoreResponsePolicy>();
            });

            // OGC API Features queryables caching policy
            options.AddPolicy("OgcQueryables", policy =>
            {
                policy.Expire(ttl.OgcQueryables);
                policy.SetVaryByRouteValue("collectionId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("ogc-metadata", "metadata");
            });

            // STAC catalog (root landing page) caching policy
            options.AddPolicy("StacCatalog", policy =>
            {
                policy.Expire(ttl.StacCatalog);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("stac-metadata", "metadata");
            });

            // STAC collections list caching policy
            options.AddPolicy("StacCollections", policy =>
            {
                policy.Expire(ttl.StacCollections);
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("stac-metadata", "metadata");
            });

            // STAC single collection caching policy
            options.AddPolicy("StacCollection", policy =>
            {
                policy.Expire(ttl.StacCollection);
                policy.SetVaryByRouteValue("collectionId");
                policy.SetVaryByQuery("f");
                policy.SetVaryByHeader("Accept");
                policy.Tag("stac-metadata", "metadata");
            });

            // Note: No default base policy - endpoints must explicitly opt into caching for
            // security. Enforced by excludeDefaultPolicy on AddBasePolicy above.
        });
    }

    private static void AddMapServerQueryDomainsPolicy(OutputCacheOptions options, OutputCacheTtlOptions ttl)
    {
        options.AddPolicy("MapServerQueryDomains", policy =>
        {
            policy.Expire(ttl.LayerMetadata);
            policy.SetVaryByRouteValue("serviceId");
            policy.SetVaryByQuery("f", "layers");
            policy.Tag("layer-metadata", "metadata");
        });
    }

    private static void ConfigureTerrainCaching(OutputCacheOptions options, OutputCacheTtlOptions ttl)
    {
        // Terrain TileJSON-compatible metadata caching policy
        options.AddPolicy("TerrainMetadata", policy =>
        {
            policy.Expire(ttl.TerrainMetadata);
            policy.SetVaryByRouteValue("datasetId");
            policy.SetVaryByHeader("Accept");
            policy.Tag("terrain", "metadata");
        });

        // Terrain-RGB finite grid tile caching policy
        options.AddPolicy("TerrainTile", policy =>
        {
            policy.AddPolicy<IdentityCodingOutputCachePolicy>();
            policy.Expire(ttl.TerrainTile);
            policy.SetVaryByRouteValue("datasetId", "z", "x", "y");
            policy.Tag("terrain", "tiles");
        });

        // Quantized-mesh terrain tile caching policy (varies by Accept / extensions for octvertexnormals)
        options.AddPolicy("TerrainQuantizedMeshTile", policy =>
        {
            policy.AddPolicy<IdentityCodingOutputCachePolicy>();
            policy.Expire(ttl.TerrainTile);
            policy.SetVaryByRouteValue("datasetId", "z", "x", "y");
            policy.SetVaryByHeader("Accept");
            policy.SetVaryByQuery("extensions");
            policy.Tag("terrain", "tiles");
        });
    }

    internal static bool HasLiveOutputCacheEntitlements(IServiceProvider services)
        => LicenseGate.HasLiveEntitlement(services, FeatureCatalog.OutputCacheKey);

    // Cache hits bypass the tile handler. Partition by the enforced byte budget so
    // entries produced before enforcement or under a larger cap cannot bypass it.
    private static KeyValuePair<string, string> ResolveTileSizeOutputCacheKey(HttpContext context)
        => new("tile-size-budget", context.RequestServices.GetRequiredService<IOptions<LimitsOptions>>()
            .Value.Tiles.MaxTileSize.ToString(CultureInfo.InvariantCulture));

    private static KeyValuePair<string, string> ResolveTenantOutputCacheKey(HttpContext context)
        => new("tenant", TenantScopeHelpers.ResolveRequestTenantId(context) ?? "<none>");

    private static KeyValuePair<string, string> ResolveQueryOutputCacheKey(HttpContext context)
        => new("query", context.Request.QueryString.Value ?? string.Empty);

    private static KeyValuePair<string, string> ResolveAnonymityOutputCacheKey(HttpContext context)
        => new("anonymity", RequestAnonymity.IsAnonymous(context) ? "anonymous" : "marked");

    internal const string ContentCodingKey = "content-coding";
    internal const string IdentityCoding = "identity";

    // Keys on the negotiated coding, not the raw header, so equivalent Accept-Encoding strings share an entry and
    // arbitrary client values cannot multiply entries. It uses the same negotiation as ConfigurationResponseETag but,
    // unlike the validator, cannot see the response type: a non-compressible response is stored once per coding unless
    // its route adds IdentityCodingOutputCachePolicy, as TerrainTile and TerrainQuantizedMeshTile do.
    internal static KeyValuePair<string, string> ResolveContentCodingOutputCacheKey(HttpContext context)
        => new(ContentCodingKey, context.Request.Headers.AcceptEncoding.Count == 0
            ? IdentityCoding
            : context.RequestServices.GetService<IResponseCompressionProvider>()?.GetCompressionProvider(context)?.EncodingName
              ?? IdentityCoding);

    // The license fingerprint is part of the cache key so edition-filtered metadata is not shared across editions.
    internal static KeyValuePair<string, string> ResolveLicenseOutputCacheKey(HttpContext context)
    {
        var provider = context.RequestServices.GetService<ILicenseStatusProvider>();
        if (provider is null)
        {
            return new KeyValuePair<string, string>("license", "<none>");
        }

        try
        {
            var status = provider.GetCurrentStatus();
            var entitlementFingerprint = ComputeActiveEntitlementFingerprint(status.Entitlements);
            return new KeyValuePair<string, string>(
                "license",
                $"{status.Edition}:{status.ValidationState}:{(status.IsValid ? "1" : "0")}:{entitlementFingerprint}");
        }
        // Intentional catch-all: this is a per-request output-cache-key resolver invoked
        // on the request-handling path. Never let cache-key resolution fault a request;
        // degrade to a sentinel key instead.
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            return new KeyValuePair<string, string>("license", "<unknown>");
        }
    }

    private static string ComputeActiveEntitlementFingerprint(IReadOnlyList<Entitlement>? entitlements)
    {
        var canonicalKeys = entitlements is null
            ? string.Empty
            : string.Join(
                '\n',
                entitlements
                    .Where(static entitlement => entitlement.IsActive)
                    .Select(static entitlement => entitlement.Key.Trim())
                    .Where(static key => key.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalKeys)));
    }
    // Test isolation: fold the per-test schema header into the output cache key so the
    // schema-routed integration server cannot replay one test's (or license-tier fixture's)
    // cached metadata to a peer running under a different schema. Only wired in when
    // HONUA_TEST_SCHEMA_HEADERS is enabled (test host only); never active in production.
    private static KeyValuePair<string, string> ResolveTestSchemaOutputCacheKey(HttpContext context)
        => new("test-schema", context.Request.Headers["X-Honua-Test-Schema"].ToString());

}

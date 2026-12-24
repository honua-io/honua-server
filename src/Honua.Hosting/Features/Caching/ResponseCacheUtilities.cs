// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Caching;

internal sealed record CachedResponse(byte[] Payload, string ContentType, string? ETag = null);

internal static class ResponseCacheUtilities
{
    private const string FeatureServerPrefix = "response:query:featureserver:service:";
    private const string OgcPrefix = "response:query:ogc:collection:";
    private const string ODataPrefix = "response:query:odata:layer:";

    internal static bool ShouldCache(HttpContext context, CacheOptions options)
    {
        if (!options.Enabled || !options.ResponseCachingEnabled)
        {
            return false;
        }

        if (!HttpMethods.IsGet(context.Request.Method))
        {
            return false;
        }

        // Admission requires an empty principal: no authenticated identity and no claims.
        if (context.User?.Identity?.IsAuthenticated == true || HasClaims(context.User))
        {
            return false;
        }

        // Credentials the authentication middleware does not turn into a principal
        // (portal tokens, API keys, embed keys, cookies, client certificates) must
        // still miss the shared cache.
        if (BypassOutputCacheOnCredentialedRequestPolicy.CarriesCredential(context))
        {
            return false;
        }

        if (ResponseCachingBlockedByInMemoryFallback(context, options))
        {
            return false;
        }

        // Only Cache-Control already written on the request or response is visible
        // here. A later middleware that sets Cache-Control is not part of this check.
        // Admission still requires an empty principal.
        if (HeaderSuppressesSharedCache(context.Request.Headers.CacheControl.ToString()) ||
            HeaderSuppressesSharedCache(context.Response.Headers.CacheControl.ToString()))
        {
            return false;
        }

        var pragma = context.Request.Headers.Pragma.ToString();
        if (pragma.Contains("no-cache", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    internal static bool ShouldBypassAdHocSpatialResponseCache(FeatureQuery query, string? filterText = null)
        => query.SpatialFilter.HasValue ||
           SqlFilterContainsSpatialOperation(query.SqlFilter) ||
           FilterTextContainsSpatialOperation(filterText);

    internal static string BuildFeatureServerKey(string serviceId, int layerId, HttpRequest request)
        => BuildKey($"{FeatureServerPrefix}{NormalizeKeyPart(serviceId)}:layer:{layerId}:", request);

    internal static string BuildFeatureServerLayerPattern(int layerId)
        => $"{FeatureServerPrefix}*:layer:{layerId}:*";

    internal static string BuildFeatureServerServicePattern(string serviceId)
        => $"{FeatureServerPrefix}{NormalizeKeyPart(serviceId)}:*";

    internal static string BuildFeatureServerLayerPattern(string serviceId, int layerId)
        => $"{FeatureServerPrefix}{NormalizeKeyPart(serviceId)}:layer:{layerId}:*";

    internal static string CanonicalOgcCollectionId(string? publicationId, string? advertisedCollectionId)
    {
        if (!string.IsNullOrWhiteSpace(publicationId))
        {
            return publicationId;
        }

        return string.IsNullOrWhiteSpace(advertisedCollectionId) ? string.Empty : advertisedCollectionId;
    }

    internal static string BuildOgcCollectionKey(string collectionId, HttpRequest request, string baseUrl)
        => BuildKey($"{OgcPrefix}{NormalizeKeyPart(collectionId)}:", request, baseUrl);

    internal static string BuildOgcCollectionPattern(string collectionId)
        => $"{OgcPrefix}{NormalizeKeyPart(collectionId)}:*";

    internal static string BuildODataLayerKey(int layerId, string? publicationId, HttpRequest request)
        => BuildKey($"{ODataPrefix}{layerId}:{publicationId}:", request);

    internal static string BuildODataLayerPattern(int layerId)
        => $"{ODataPrefix}{layerId}:*";

    internal static string BuildFeatureServerPattern()
        => $"{FeatureServerPrefix}*";

    internal static string BuildOgcPattern()
        => $"{OgcPrefix}*";

    internal static string BuildODataPattern()
        => $"{ODataPrefix}*";

    // A cancelled request must not skip the namespace bump.
    internal static async Task InvalidateSharedQueryResponsesAsync(HttpContext context)
    {
        if (!TryGetRequestServices(context, out var services))
        {
            return;
        }

        var invalidator = services.GetService<IQueryResponseCacheInvalidator>();
        if (invalidator is null)
        {
            return;
        }

        await invalidator.InvalidateQueryResponsesAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // A saved policy can hide rows or fields that the origin, the CDN and promoted exports still hold, whichever Layers it names.
    internal static async Task InvalidateAfterReadPolicyChangeAsync(HttpContext context)
    {
        if (TryGetRequestServices(context, out var services) &&
            services.GetService<OutputCacheInvalidationService>() is { } invalidation)
        {
            await invalidation.InvalidateEverythingAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static CachedResponse CreateCachedResponse(byte[] payload, string contentType, IETagService etagService)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(contentType);
        ArgumentNullException.ThrowIfNull(etagService);

        var etag = etagService.ComputeETag(payload);
        return new CachedResponse(payload, contentType, etag);
    }

    internal static IResult CreateResultFromCachedResponse(
        HttpContext context,
        CachedResponse cached,
        IETagService etagService)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(etagService);

        if (cached.ETag is not null)
        {
            return new ResponseETagCachedResult(cached, etagService);
        }

        return CreateResponseResult(context, cached, etagService);
    }

    private sealed class ResponseETagCachedResult(CachedResponse cached, IETagService etagService) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var etag = await ConfigurationResponseETag.ForResponseAsync(httpContext, cached.ETag!, cached.ContentType)
                .ConfigureAwait(false);
            await CreateResponseResult(httpContext, cached with { ETag = etag }, etagService)
                .ExecuteAsync(httpContext).ConfigureAwait(false);
        }
    }

    private static IResult CreateResponseResult(HttpContext context, CachedResponse cached, IETagService etagService)
    {
        if (!string.IsNullOrWhiteSpace(cached.ETag))
        {
            var ifMatch = context.Request.Headers.IfMatch.ToString();
            if (!string.IsNullOrEmpty(ifMatch) && !etagService.MatchesPrecondition(ifMatch, cached.ETag))
            {
                return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
            }

            var ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
            if (!etagService.IsModified(ifNoneMatch, cached.ETag))
            {
                etagService.SetCacheHeaders(context.Response, cached.ETag);
                context.Response.Headers.Remove("Content-Type");
                context.Response.ContentLength = 0;
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            etagService.SetCacheHeaders(context.Response, cached.ETag);
        }

        return Results.Bytes(cached.Payload, cached.ContentType);
    }

    private static string BuildKey(string prefix, HttpRequest request, string? ogcBaseUrl = null)
    {
        var tenant = TenantScopeHelpers.ResolveRequestTenantId(request.HttpContext);
        string?[] fields =
        [
            request.Method,
            request.Scheme,
            request.Host.Value,
            request.PathBase.Value ?? string.Empty,
            request.Path.Value ?? string.Empty,
            ogcBaseUrl is null ? BuildCanonicalQueryString(request.Query) : request.QueryString.Value,
            request.Headers.Accept.ToString(),
            request.Headers["Prefer"].ToString(),
            ogcBaseUrl is null ? tenant ?? "<none>" : tenant,
            ResolveLicenseKey(request),
            ResolveTestSchemaKey(request)
        ];
        var keyMaterial = BuildKeyMaterial(ogcBaseUrl, fields);

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial)))
            .ToLowerInvariant();

        return string.Concat(prefix, hash);
    }

    // Frame all fields because queries, headers and URLs can contain delimiters.
    // OGC self links include the public base URL and the wire query. Keep their versioned
    // representation (including nulls) separate from the canonical query cache keys.
    private static string BuildKeyMaterial(string? ogcBaseUrl, string?[] fields)
    {
        var material = new StringBuilder();
        if (ogcBaseUrl is not null)
        {
            material.Append(CultureInfo.InvariantCulture, $"ogc:2|{ogcBaseUrl.Length}:{ogcBaseUrl}");
        }

        foreach (var field in fields)
        {
            if (ogcBaseUrl is null)
            {
                material.Append(CultureInfo.InvariantCulture, $"{field?.Length ?? 0}:{field}|");
            }
            else
            {
                material.Append(CultureInfo.InvariantCulture, $"{field?.Length ?? -1}:{field}");
            }
        }

        return material.ToString();
    }

    private static string BuildCanonicalQueryString(IQueryCollection query)
    {
        if (query.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(query.Count);
        foreach (var entry in query.OrderBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Parameter names are sorted. Repeated values stay in arrival order so
            // orderByFields=NAME&orderByFields=POP and the reverse do not share a key.
            foreach (var value in entry.Value)
            {
                var valueText = value ?? string.Empty;
                parts.Add(string.Concat(
                    "k",
                    entry.Key.Length.ToString(CultureInfo.InvariantCulture),
                    ":",
                    entry.Key,
                    "v",
                    valueText.Length.ToString(CultureInfo.InvariantCulture),
                    ":",
                    valueText));
            }
        }

        return string.Join('&', parts);
    }

    private static bool HasClaims(ClaimsPrincipal? user)
    {
        if (user is null)
        {
            return false;
        }

        foreach (var identity in user.Identities)
        {
            if (identity.Claims.Any())
            {
                return true;
            }
        }

        return false;
    }

    // A process-local store (no distributed cache, distributed memory, or the
    // fallback dictionary) is not shared across instances. Response caching stays
    // off there unless the single-instance opt-in is set. Unit tests that do not
    // register a health checker keep the previous allow behavior.
    private static bool ResponseCachingBlockedByInMemoryFallback(HttpContext context, CacheOptions options)
    {
        if (options.ResponseCachingAllowInMemoryFallback)
        {
            return false;
        }

        if (!TryGetRequestServices(context, out var services))
        {
            return false;
        }

        var health = services.GetService<ICacheHealthChecker>();
        return health?.IsProcessLocal == true;
    }

    private static bool HeaderSuppressesSharedCache(string header)
        => header.Contains("no-cache", StringComparison.OrdinalIgnoreCase) ||
           header.Contains("no-store", StringComparison.OrdinalIgnoreCase);

    // DefaultHttpContext throws when RequestServices was never assigned. Key
    // helpers run from unit tests that do not install a provider; those requests
    // have no license to vary on.
    internal static bool TryGetRequestServices(HttpContext context, out IServiceProvider services)
    {
        try
        {
            services = context.RequestServices;
        }
        catch (InvalidOperationException)
        {
            services = null!;
            return false;
        }

        return services is not null;
    }

    private static string ResolveLicenseKey(HttpRequest request)
    {
        if (!TryGetRequestServices(request.HttpContext, out _))
        {
            return "<none>";
        }

        return OutputCachingRegistration.ResolveLicenseOutputCacheKey(request.HttpContext).Value;
    }

    private static string ResolveTestSchemaKey(HttpRequest request)
    {
        if (!TryGetRequestServices(request.HttpContext, out var services))
        {
            return string.Empty;
        }

        var configuration = services.GetService<IConfiguration>();
        if (configuration is null || !configuration.GetValue<bool>("HONUA_TEST_SCHEMA_HEADERS"))
        {
            return string.Empty;
        }

        return request.Headers["X-Honua-Test-Schema"].ToString();
    }

    private static bool SqlFilterContainsSpatialOperation(SqlFragment? sqlFilter)
        => sqlFilter?.Sql?.Contains("ST_", StringComparison.OrdinalIgnoreCase) == true ||
           sqlFilter?.Sql?.Contains("&&", StringComparison.Ordinal) == true;

    private static bool FilterTextContainsSpatialOperation(string? filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText))
        {
            return false;
        }

        return filterText.Contains("geo.", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("geography'", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("geometry'", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("Geometry", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("BBOX", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_INTERSECTS", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("INTERSECTS", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_CONTAINS", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_WITHIN", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_CROSSES", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_TOUCHES", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_OVERLAPS", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_DISJOINT", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_EQUALS", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_DWITHIN", StringComparison.OrdinalIgnoreCase) ||
               filterText.Contains("S_BEYOND", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeKeyPart(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "unknown";
        }

        var trimmed = value.Trim();
        var buffer = new char[trimmed.Length];
        var length = 0;

        // Manual buffer fill (not LINQ Select) to avoid per-character allocations
        // in this hot key-normalization path.
        foreach (var normalized in (trimmed).Select(ch => char.ToLowerInvariant(ch)))
        {
            buffer[length++] = char.IsLetterOrDigit(normalized) || normalized is '-' or '_' or '.'
                ? normalized
                : '_';
        }

        return new string(buffer, 0, length);
    }
}

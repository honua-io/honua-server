// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Caching;

internal readonly record struct MetadataCacheStamp(long ConfigGeneration, long InvalidationGeneration);

internal sealed class JsonMetadataCacheRequest<T>
{
    internal required string? CacheKey { get; init; }

    internal required JsonTypeInfo<T> TypeInfo { get; init; }

    internal string ContentType { get; init; } = "application/json; charset=utf-8";

    // Indented documents are cached apart from the compact ones.
    internal bool Indented { get; init; }

    internal required Func<Task<T>> BuildAsync { get; init; }

    internal byte[] Serialize(T payload)
        => Indented ? IndentedJson.Serialize(payload, TypeInfo) : JsonSerializer.SerializeToUtf8Bytes(payload, TypeInfo);

    internal JsonMetadataCacheRequest<T> IndentedWhenRequested(HttpContext context)
        => !IndentedJson.IsRequested(context.Request.Query)
            ? this
            : new() { CacheKey = CacheKey, TypeInfo = TypeInfo, ContentType = ContentType, BuildAsync = BuildAsync, Indented = true };

    internal IResult Respond(T payload)
        => Indented ? Results.Bytes(IndentedJson.Serialize(payload, TypeInfo), ContentType) : Results.Json(payload, TypeInfo, contentType: ContentType);
}

internal sealed class CachedMetadataDocument(byte[] bytes, string contentType, string? contentETag)
{
    internal byte[] Bytes { get; } = bytes;

    internal string ContentType { get; } = contentType;

    internal string? ContentETag { get; } = contentETag;

    internal CachedUtf8ContentResult ToResult() => new(Bytes, ContentType, ContentETag);
}

internal sealed class MetadataDocumentByteCache
{
    private const int MaxEntriesPerGeneration = 256;
    private static readonly TimeSpan DefaultEntryTtl = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _entryTtl;
    private long _invalidationGeneration;
    private volatile GenerationBucket _bucket = new(0, 0);

    internal MetadataDocumentByteCache()
        : this(TimeProvider.System, DefaultEntryTtl)
    {
    }

    internal MetadataDocumentByteCache(TimeProvider timeProvider, TimeSpan entryTtl)
    {
        _timeProvider = timeProvider;
        _entryTtl = entryTtl;
    }

    internal void Invalidate() => Interlocked.Increment(ref _invalidationGeneration);

    internal MetadataCacheStamp CaptureStamp(long configGeneration) =>
        new(configGeneration, Volatile.Read(ref _invalidationGeneration));

    internal static async ValueTask<long> ResolveConfigGenerationAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var source = context.RequestServices.GetService<IConfigurationGenerationSource>();
        return source is null ? 0 : await source.GetGenerationAsync(cancellationToken).ConfigureAwait(false);
    }

    internal CachedMetadataDocument? Get(MetadataCacheStamp stamp, string key)
    {
        if (Volatile.Read(ref _invalidationGeneration) != stamp.InvalidationGeneration)
        {
            return null;
        }

        var bucket = TryGetOrAdvanceBucket(stamp);
        if (bucket is null || !bucket.Entries.TryGetValue(key, out var entry))
        {
            return null;
        }

        if (_timeProvider.GetElapsedTime(entry.CreatedTicks) <= _entryTtl)
        {
            return entry.Document;
        }

        bucket.Entries.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry));
        return null;
    }

    internal CachedMetadataDocument Set(MetadataCacheStamp stamp, string key, CachedMetadataDocument document)
    {
        if (Volatile.Read(ref _invalidationGeneration) != stamp.InvalidationGeneration)
        {
            return document;
        }

        var bucket = TryGetOrAdvanceBucket(stamp);
        if (bucket is not null && HasRoom(bucket))
        {
            bucket.Entries[key] = new CacheEntry(document, _timeProvider.GetTimestamp());
        }

        return document;
    }

    private bool HasRoom(GenerationBucket bucket)
    {
        if (bucket.Entries.Count < MaxEntriesPerGeneration)
        {
            return true;
        }

        foreach (var pair in bucket.Entries)
        {
            if (_timeProvider.GetElapsedTime(pair.Value.CreatedTicks) > _entryTtl)
            {
                bucket.Entries.TryRemove(pair);
            }
        }

        return bucket.Entries.Count < MaxEntriesPerGeneration;
    }

    internal static CachedMetadataDocument CreateDocument(ReadOnlySpan<byte> bytes, string contentType, IETagService? etagService)
    {
        var copy = bytes.ToArray();
        var etag = etagService?.ComputeETag(copy);
        return new CachedMetadataDocument(copy, contentType, etag);
    }

    internal static async Task<IResult> GetOrBuildJsonAsync<T>(
        HttpContext context,
        JsonMetadataCacheRequest<T> request)
    {
        var cacheKey = request.CacheKey;
        if (cacheKey is null ||
            HasQueryToken(context.Request) ||
            ShouldBypassForCallerScopedReadSecurity(context) ||
            context.RequestServices.GetService<MetadataDocumentByteCache>() is not { } docCache)
        {
            return request.Respond(await request.BuildAsync().ConfigureAwait(false));
        }

        var effectiveKey = request.Indented ? $"{cacheKey}|pjson" : cacheKey;
        var scopedKey = ScopeKeyForRequest(context, effectiveKey);
        var configGeneration = await ResolveConfigGenerationAsync(context, context.RequestAborted)
            .ConfigureAwait(false);
        var stamp = docCache.CaptureStamp(configGeneration);
        if (docCache.Get(stamp, scopedKey) is { } hit)
        {
            return hit.ToResult();
        }

        var payload = await request.BuildAsync().ConfigureAwait(false);
        if (context.Response.GetTypedHeaders().CacheControl?.NoStore == true)
        {
            return request.Respond(payload);
        }

        var bytes = request.Serialize(payload);
        var etag = context.RequestServices.GetService<IETagService>()?.ComputeETag(bytes);
        var document = new CachedMetadataDocument(bytes, request.ContentType, etag);
        return docCache.Set(stamp, scopedKey, document).ToResult();
    }

    // Partition every cached document centrally by tenant, active schema, test-schema override,
    // and license edition so schema-per-tenant or edition-varying payloads never cross boundaries.
    internal static string ScopeKeyForRequest(HttpContext context, string cacheKey)
    {
        var tenantId = TenantScopeHelpers.ResolveRequestTenantId(context) ?? "<none>";
        var schema = SchemaContext.AmbientCurrentSchema
            ?? context.RequestServices?.GetService<ISchemaContext>()?.CurrentSchema
            ?? "default";
        var testSchema = ResolveTestSchemaHeader(context);
        var licenseSnapshot = context.RequestServices?.GetService<ILicenseEntitlementService>()?.GetSnapshot();
        var sb = PooledTextBuilder.Rent();
        try
        {
            sb.Append("t:").Append(tenantId)
                .Append("|s:").Append(schema)
                .Append("|ts:").Append(testSchema)
                .Append("|l:");
            if (licenseSnapshot is null)
            {
                sb.Append("none");
            }
            else
            {
                sb.Append(licenseSnapshot.EditionName)
                    .Append(':')
                    .Append(licenseSnapshot.SnapshotVersion);
            }

            sb.Append("|u:");
            AppendCallerIdentityScope(sb, context.User);
            sb.Append("|k:").Append(cacheKey);
            return HashKey(sb);
        }
        finally
        {
            PooledTextBuilder.Return(sb);
        }
    }

    internal static bool ShouldBypassForCallerScopedReadSecurity(HttpContext context)
        => context.User?.Identity?.IsAuthenticated == true
           && context.RequestServices?.GetService<IRowLevelSecurityFilterSource>() is not null;

    private static readonly string[] RoleClaimTypes = [ClaimTypes.Role, "role", "roles"];
    private static readonly string[] PermissionClaimTypes = ["permission", "scope", "scp"];
    private static readonly string[] GroupClaimTypes = ["group", "groups"];

    private static void AppendCallerIdentityScope(StringBuilder sb, ClaimsPrincipal? principal)
    {
        var identity = principal?.Identity;
        if (principal is null || identity?.IsAuthenticated != true)
        {
            sb.Append("auth:0:|issuer:0:|principal:0:|apikey:0:|roles:0:|perms:0:|groups:0:");
            return;
        }

        var authType = identity.AuthenticationType ?? string.Empty;
        var issuer = CanonicalSecurityActor.FindStampedValue(principal, OwnerIdentityScope.SubjectIssuerClaim)
            ?? principal.FindFirstValue("iss")
            ?? string.Empty;
        var subject = principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? principal.FindFirstValue("sub")
            ?? identity.Name
            ?? string.Empty;
        var apiKeyId = principal.FindFirstValue("api_key_id") ?? string.Empty;

        AppendLengthPrefixedSegment(sb, "auth:", authType);
        AppendLengthPrefixedSegment(sb, "|issuer:", issuer);
        AppendLengthPrefixedSegment(sb, "|principal:", subject);
        AppendLengthPrefixedSegment(sb, "|apikey:", apiKeyId);
        AppendClaimSet(sb, "|roles:", new ClaimSetSelector(principal, RoleClaimTypes, StringComparer.OrdinalIgnoreCase));
        AppendClaimSet(sb, "|perms:", new ClaimSetSelector(principal, PermissionClaimTypes, StringComparer.Ordinal));
        AppendClaimSet(sb, "|groups:", new ClaimSetSelector(principal, GroupClaimTypes, StringComparer.OrdinalIgnoreCase));
    }

    private static void AppendLengthPrefixedSegment(StringBuilder sb, string label, string value)
        => sb.Append(CultureInfo.InvariantCulture, $"{label}{value.Length}:{value}");

    private static void AppendClaimSet(StringBuilder sb, string label, ClaimSetSelector selector)
    {
        var values = selector.Principal.Claims
            .Where(claim => MatchesClaimType(claim.Type, selector.ClaimTypes) && !string.IsNullOrWhiteSpace(claim.Value))
            .Select(static claim => claim.Value)
            .Distinct(selector.Comparer)
            .OrderBy(static value => value, selector.Comparer)
            .ToArray();

        sb.Append(label);
        if (values.Length == 0)
        {
            sb.Append("0:");
            return;
        }

        sb.Append(CultureInfo.InvariantCulture, $"{values.Length}:");
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            var value = values[i];
            sb.Append(CultureInfo.InvariantCulture, $"{value.Length}:{value}");
        }
    }

    private static bool MatchesClaimType(string claimType, string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (string.Equals(claimType, candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private readonly record struct ClaimSetSelector(ClaimsPrincipal Principal, string[] ClaimTypes, StringComparer Comparer);

    private static string ResolveTestSchemaHeader(HttpContext context)
    {
        if (context.RequestServices?.GetService<IConfiguration>() is { } configuration
            && configuration.GetValue<bool>("HONUA_TEST_SCHEMA_HEADERS")
            && context.Request.Headers.TryGetValue("X-Honua-Test-Schema", out var headerSchema))
        {
            return headerSchema.ToString().Trim();
        }

        return string.Empty;
    }

    // Must match the query keys BaseUrlResolver.PreserveToken copies into document links.
    internal static bool HasQueryToken(HttpRequest request) =>
        request.Query.ContainsKey("token");

    internal static string HashKey(StringBuilder keyBuilder)
    {
        using var buffer = new PooledByteBuffer(Math.Max(keyBuilder.Length, 1));
        PooledTextBuilder.EncodeUtf8(keyBuilder, buffer);

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(buffer.WrittenSpan, hash);
        return Convert.ToHexString(hash[..16]);
    }

    private GenerationBucket? TryGetOrAdvanceBucket(MetadataCacheStamp stamp)
    {
        while (true)
        {
            var current = _bucket;
            var comparison = CompareStamps(stamp, current.Stamp);
            if (comparison == 0)
            {
                return current;
            }

            if (comparison < 0)
            {
                return null;
            }

            var replacement = new GenerationBucket(stamp.ConfigGeneration, stamp.InvalidationGeneration);
            if (Interlocked.CompareExchange(ref _bucket, replacement, current) == current)
            {
                return replacement;
            }
        }
    }

    private static int CompareStamps(MetadataCacheStamp left, MetadataCacheStamp right)
    {
        var configCompare = left.ConfigGeneration.CompareTo(right.ConfigGeneration);
        return configCompare != 0
            ? configCompare
            : left.InvalidationGeneration.CompareTo(right.InvalidationGeneration);
    }

    private readonly record struct CacheEntry(CachedMetadataDocument Document, long CreatedTicks);

    private sealed class GenerationBucket(long configGeneration, long invalidationGeneration)
    {
        internal MetadataCacheStamp Stamp { get; } = new(configGeneration, invalidationGeneration);

        internal ConcurrentDictionary<string, CacheEntry> Entries { get; } = new(StringComparer.Ordinal);
    }
}

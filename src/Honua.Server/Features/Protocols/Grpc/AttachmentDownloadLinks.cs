// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Protocols.Grpc;

// Short-lived signed download links for attachments kept in local file storage, which has no
// presigned URLs of its own. The caller's read access is checked when the link is issued; like a
// cloud presigned URL, an issued link keeps working until it expires.
internal sealed class AttachmentDownloadLinks(IDataProtectionProvider protection)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    internal const string RoutePrefix = "/api/v1/attachments/downloads/";

    private readonly ITimeLimitedDataProtector _protector = protection
        .CreateProtector("Honua.AttachmentDownloadLinks.v1")
        .ToTimeLimitedDataProtector();

    // Builds an absolute link on the configured public base URL, or else on the origin this request
    // called (the link goes back only to this caller, so its own Host is safe to echo). Returns null
    // when no acceptable origin is known. Plain HTTP is used only for a request that arrived over HTTP.
    public string? CreateUrl(HttpContext context, AttachmentDownloadTarget target, DateTimeOffset expires)
    {
        var request = context.Request;
        var baseUrl = BaseUrlResolver.TryGetConfiguredBaseUrl(
            context.RequestServices.GetRequiredService<IConfiguration>(), out var configured)
            ? configured
            : $"{request.Scheme}://{request.Host.Value}{request.PathBase.Value}";
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var origin) ||
            !(origin.Scheme == Uri.UriSchemeHttps || (origin.Scheme == Uri.UriSchemeHttp && !request.IsHttps)))
        {
            return null;
        }
        var bound = target with
        {
            TenantId = NormalizeNullable(target.TenantId) ?? NormalizeNullable(TenantScopeHelpers.ResolveRequestTenantId(context)),
            SchemaName = NormalizeNullable(target.SchemaName) ?? ResolveRequestSchemaName(context),
        };
        return string.Concat(baseUrl.TrimEnd('/'), RoutePrefix, Issue(bound, expires));
    }

    internal static string? ResolveRequestSchemaName(HttpContext context)
        => NormalizeNullable(context.RequestServices?.GetService<ISchemaContext>()?.CurrentSchema
            ?? SchemaContext.AmbientCurrentSchema);

    internal static string? NormalizeNullable(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal string Issue(AttachmentDownloadTarget target, DateTimeOffset expires)
        => _protector.Protect(target.Encode(), expires);

    internal AttachmentDownloadTarget? Read(string token)
    {
        try
        {
            return AttachmentDownloadTarget.Decode(_protector.Unprotect(token));
        }
        // Tampered, expired, foreign-key and malformed tokens all mean "no such link".
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}

internal sealed record AttachmentDownloadTarget
{
    private const string PayloadVersion = "v2";

    public required int LayerId { get; init; }

    public required long FeatureId { get; init; }

    public required long AttachmentId { get; init; }

    public required string StoragePath { get; init; }

    public string? TenantId { get; init; }

    public string? SchemaName { get; init; }

    internal string Encode() => string.Concat(
        PayloadVersion, ":",
        LayerId.ToString(CultureInfo.InvariantCulture), ":",
        FeatureId.ToString(CultureInfo.InvariantCulture), ":",
        AttachmentId.ToString(CultureInfo.InvariantCulture), ":",
        EncodeSegment(AttachmentDownloadLinks.NormalizeNullable(TenantId)), ":",
        EncodeSegment(AttachmentDownloadLinks.NormalizeNullable(SchemaName)), ":",
        EncodeSegment(StoragePath));

    internal static AttachmentDownloadTarget? Decode(string value)
    {
        var span = value.AsSpan();
        if (!span.StartsWith(PayloadVersion + ":", StringComparison.Ordinal))
        {
            return null;
        }

        span = span[(PayloadVersion.Length + 1)..];
        var cursor = new SegmentCursor(span);
        if (ReadInt(cursor) is not { } layerId
            || ReadLong(cursor) is not { } featureId
            || ReadLong(cursor) is not { } attachmentId
            || ReadDelimitedSegment(cursor) is not { Ok: true, Value: var tenantId }
            || ReadDelimitedSegment(cursor) is not { Ok: true, Value: var schemaName }
            || ReadTrailingSegment(cursor) is not { Ok: true, Value: var storagePath }
            || !cursor.IsEmpty
            || storagePath is null)
        {
            return null;
        }

        return new AttachmentDownloadTarget
        {
            LayerId = layerId,
            FeatureId = featureId,
            AttachmentId = attachmentId,
            StoragePath = storagePath,
            TenantId = AttachmentDownloadLinks.NormalizeNullable(tenantId),
            SchemaName = AttachmentDownloadLinks.NormalizeNullable(schemaName),
        };
    }

    private sealed class SegmentCursor(ReadOnlySpan<char> value)
    {
        private readonly string _text = value.ToString();
        private int _offset;

        public bool IsEmpty => _offset >= _text.Length;

        public ReadOnlySpan<char> Remaining => _text.AsSpan(_offset);

        public void Advance(int count) => _offset += count;
    }

    private static string EncodeSegment(string? value)
        => value is null
            ? "-1:"
            : string.Concat(value.Length.ToString(CultureInfo.InvariantCulture), ":", value);

    private static int? ReadInt(SegmentCursor cursor)
    {
        var span = cursor.Remaining;
        var sep = span.IndexOf(':');
        if (sep <= 0 || !int.TryParse(span[..sep], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            return null;
        }

        cursor.Advance(sep + 1);
        return parsed;
    }

    private static long? ReadLong(SegmentCursor cursor)
    {
        var span = cursor.Remaining;
        var sep = span.IndexOf(':');
        if (sep <= 0 || !long.TryParse(span[..sep], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            return null;
        }

        cursor.Advance(sep + 1);
        return parsed;
    }

    private static (bool Ok, string? Value) ReadDelimitedSegment(SegmentCursor cursor)
    {
        var segment = ReadTrailingSegment(cursor);
        if (!segment.Ok || cursor.IsEmpty || cursor.Remaining[0] != ':')
        {
            return (false, null);
        }

        cursor.Advance(1);
        return segment;
    }

    private static (bool Ok, string? Value) ReadTrailingSegment(SegmentCursor cursor)
    {
        var span = cursor.Remaining;
        var sep = span.IndexOf(':');
        if (sep <= 0)
        {
            return (false, null);
        }

        var lenSpan = span[..sep];
        cursor.Advance(sep + 1);
        if (lenSpan.SequenceEqual("-1"))
        {
            return (true, null);
        }

        if (!int.TryParse(lenSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            || length > cursor.Remaining.Length)
        {
            return (false, null);
        }

        var value = cursor.Remaining[..length].ToString();
        cursor.Advance(length);
        return (true, value);
    }
}

internal static class AttachmentDownloadEndpoints
{
    public static IEndpointRouteBuilder MapAttachmentDownloadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapGet(AttachmentDownloadLinks.RoutePrefix + "{token}", HandleDownload)
            .WithName("DownloadSignedAttachment")
            .WithMetadata(StreamedDownloadEndpointMetadata.Instance)
            .WithDisplayName("Signed Attachment Download")
            .WithSummary("Download an attachment through a signed link")
            .WithDescription("Serves the attachment named by a short-lived link that gRPC GetAttachmentUrl issues for local file storage")
            .WithTags("Attachments")
            // The signed token is the credential; the caller's read access was checked when it was issued.
            .AllowAnonymous()
            .CacheOutput(policy => policy.NoCache());
        return endpoints;
    }

    internal static async Task<IResult> HandleDownload(string token, HttpContext context)
    {
        var services = context.RequestServices;
        if (services.GetRequiredService<AttachmentDownloadLinks>().Read(token) is not { } target
            || !IsTenantAndSchemaBindingValid(context, target)
            || PinSchemaContext(services, target.SchemaName) is not { } schemaPin)
        {
            return TypedResults.NotFound();
        }

        PinTenantContextIfUnbound(services, target.TenantId);
        try
        {
            return await ServeAttachmentAsync(context, services, target).ConfigureAwait(false);
        }
        finally
        {
            schemaPin.Restore();
        }
    }

    private static async Task<IResult> ServeAttachmentAsync(
        HttpContext context, IServiceProvider services, AttachmentDownloadTarget target)
    {
        var content = await services.GetRequiredService<IAttachmentStore>()
            .DownloadAsync(target.LayerId, target.FeatureId, target.AttachmentId, context.RequestAborted)
            .ConfigureAwait(false);
        if (content is not { } found || !string.Equals(found.Attachment.StoragePath, target.StoragePath, StringComparison.Ordinal))
        {
            if (content is { } stale)
            {
                await stale.Content.DisposeAsync().ConfigureAwait(false);
            }
            return TypedResults.NotFound();
        }
        // The stored content type is client-supplied; forbid sniffing and force a download. The link
        // is a short-lived credential, so no shared cache may keep the bytes past its expiry.
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers.CacheControl = "private, no-store";
        return Results.File(found.Content, found.Attachment.ContentType, found.Attachment.Filename, enableRangeProcessing: true);
    }

    private readonly record struct SchemaPin(SchemaContext? Target, string? Previous)
    {
        public void Restore()
        {
            if (Target is not null)
            {
                Target.CurrentSchema = Previous;
            }
        }
    }

    private static SchemaPin? PinSchemaContext(IServiceProvider services, string? targetSchema)
    {
        if (string.IsNullOrWhiteSpace(targetSchema))
        {
            return new SchemaPin(null, null);
        }

        if (services.GetService<SchemaContext>() is { } mutableSchema)
        {
            var previous = mutableSchema.CurrentSchema;
            mutableSchema.CurrentSchema = targetSchema;
            return new SchemaPin(mutableSchema, previous);
        }

        var allowed = services.GetService<ISchemaContext>() is not { CurrentSchema: { } activeSchema }
            || string.Equals(activeSchema, targetSchema, StringComparison.Ordinal);
        return allowed ? new SchemaPin(null, null) : null;
    }

    private static void PinTenantContextIfUnbound(IServiceProvider services, string? targetTenantId)
    {
        if (!string.IsNullOrWhiteSpace(targetTenantId)
            && services.GetService<ITenantContext>() is RequestTenantContext mutableTenant
            && mutableTenant.Source is TenantContextSource.Default or TenantContextSource.Anonymous)
        {
            mutableTenant.Set(targetTenantId, TenantContextSource.Claim);
        }
    }

    private static bool IsTenantAndSchemaBindingValid(HttpContext context, AttachmentDownloadTarget target)
    {
        if (!string.IsNullOrWhiteSpace(target.SchemaName) && !IsSafeSchemaIdentifier(target.SchemaName))
        {
            return false;
        }

        return !HasConflictingRequestTenant(context, target.TenantId)
            && IsSchemaRoutingBindingValid(context.RequestServices, target);
    }

    private static bool HasConflictingRequestTenant(HttpContext context, string? targetTenantId)
    {
        if (context.Request.Headers.TryGetValue(TenantContextOptions.TenantHeaderName, out var rawHeader))
        {
            var headerTenant = AttachmentDownloadLinks.NormalizeNullable(rawHeader.ToString());
            if (headerTenant is not null
                && !string.Equals(headerTenant, targetTenantId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        var tenantContext = context.RequestServices.GetService<ITenantContext>();
        return tenantContext is not null
            && tenantContext.Source is TenantContextSource.Claim or TenantContextSource.Header
            && !string.Equals(tenantContext.TenantId, targetTenantId, StringComparison.Ordinal);
    }

    private static bool IsSchemaRoutingBindingValid(IServiceProvider services, AttachmentDownloadTarget target)
    {
        var tenantOptions = services.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (tenantOptions?.Enabled == true && string.IsNullOrWhiteSpace(target.TenantId))
        {
            return false;
        }

        var schemaOptions = services.GetService<IOptions<TenantSchemaOptions>>()?.Value;
        if (schemaOptions?.Enabled != true)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(target.TenantId)
            && schemaOptions.UnroutedTenantIds.Contains(target.TenantId, StringComparer.Ordinal))
        {
            return string.IsNullOrWhiteSpace(target.SchemaName);
        }

        if (string.IsNullOrWhiteSpace(target.TenantId) || string.IsNullOrWhiteSpace(target.SchemaName))
        {
            return false;
        }

        var resolver = services.GetService<ITenantSchemaResolver>();
        return resolver is null
            || (resolver.TryResolveSchema(target.TenantId, out var expectedSchema)
                && string.Equals(expectedSchema, target.SchemaName, StringComparison.Ordinal));
    }

    private static bool IsSafeSchemaIdentifier(string value)
    {
        if (value.Length == 0 || value.Length > 63
            || value[0] is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_'))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}

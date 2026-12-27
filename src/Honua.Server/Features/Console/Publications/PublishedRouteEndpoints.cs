// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Publishing.Content;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Console.Publications;

internal static class PublishedRouteEndpoints
{
    private const string OriginHeaderName = "Origin";
    private const string RefererHeaderName = "Referer";
    private const string NullOrigin = "null";

    internal sealed class PublishedRouteLog;

    public static void MapPublishedRouteEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/published")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Published");

        group.MapGet("/{*routeSlug}", HandleRead)
            .WithDisplayName("Read Published Artifact")
            .WithSummary("Resolves a route slug to the active version (or a specific revision via ?version=), enforcing visibility, public-link (?link=&token=), and embed (?embed=true) policy.")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            // Visibility, the active version and public links can change on another task, and every read
            // must be checked against them, so no task may replay a stored response.
            .CacheOutput(static policy => policy.NoCache());
    }

    private static async Task<IResult> HandleRead(
        string routeSlug,
        [FromServices] IContentPublicationService service,
        [FromServices] IAuditLog auditLog,
        [FromServices] ILogger<PublishedRouteLog> logger,
        HttpContext context,
        [FromQuery] string? version = null,
        [FromQuery] string? link = null,
        [FromQuery] string? token = null,
        [FromQuery] bool? embed = null,
        [FromQuery] string? expand = null)
    {
        using var activity = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.RouteResolve);
        try
        {
            var route = await service.ResolveRouteAsync(routeSlug, context.RequestAborted).ConfigureAwait(false);
            activity?.SetTag(ContentPublicationTelemetry.TagRouteSlug, routeSlug);
            if (route is null || route.Lifecycle != ContentPublicationLifecycle.Active)
            {
                return StandardErrorHelpers.CreateNotFound(context, "Published route not found.");
            }

            activity?.SetTag(ContentPublicationTelemetry.TagPublicationId, route.PublicationId);

            var now = DateTimeOffset.UtcNow;
            var linkProvided = !string.IsNullOrWhiteSpace(link);
            var linkAuthorized = linkProvided
                && ContentPublicLinkVerifier.TryAuthorize(route.Policy.PublicLink, link, token, now);

            ContentPublicationVersion? activeVersion = null;

            if (!linkAuthorized)
            {
                if (RequiresOwnerGate(route.Policy))
                {
                    activeVersion = await service.GetVersionAsync(route.PublicationId, route.ActiveVersionId, context.RequestAborted).ConfigureAwait(false);
                }

                var accessError = RequireRouteAccess(context, route.Policy, activeVersion);
                if (accessError is not null)
                {
                    if (linkProvided)
                    {
                        ContentPublicationEndpointsLog.PublicLinkDenied(logger, routeSlug);
                        await ContentPublicationAudit.RecordAsync(
                            auditLog, context, "content-publication.public-link.denied", AuditOutcome.Denied, route.PublicationId,
                            eventType: AuditEventType.Authorization).ConfigureAwait(false);
                    }

                    return accessError;
                }
            }

            if (embed == true && !IsEmbedRequestAuthorized(context.Request, route.Policy.Embed))
            {
                ContentPublicationEndpointsLog.EmbedDenied(logger, routeSlug);
                await ContentPublicationAudit.RecordAsync(
                    auditLog, context, "content-publication.embed.denied", AuditOutcome.Denied, route.PublicationId,
                    eventType: AuditEventType.Authorization).ConfigureAwait(false);
                return StandardErrorHelpers.CreateForbidden(context, "Embedding is not permitted for this artifact.");
            }

            ContentPublicationVersion? resolved = activeVersion;
            if (!string.IsNullOrWhiteSpace(version))
            {
                using var preview = HonuaTelemetry.StartActivity(ContentPublicationTelemetry.RevisionPreview);
                resolved = await service.GetVersionAsync(route.PublicationId, version, context.RequestAborted).ConfigureAwait(false);
            }
            else if (resolved is null)
            {
                resolved = await service.GetVersionAsync(route.PublicationId, route.ActiveVersionId, context.RequestAborted).ConfigureAwait(false);
            }

            var accessMode = linkAuthorized ? RouteAccessMode.PublicLink : RouteAccessMode.Direct;
            if (resolved is null || !await IsHistoricalVersionExposedAsync(context, (route, resolved), accessMode).ConfigureAwait(false))
            {
                return StandardErrorHelpers.CreateNotFound(context, "Published version not found.");
            }

            var includeDependencies = string.Equals(expand, "dependencies", StringComparison.OrdinalIgnoreCase);
            var view = ContentPublicationProjections.ToPublishedView(route, resolved, includeDependencies);

            if (embed == true && route.Policy.Embed.FrameAncestors is { Count: > 0 } frameAncestors)
            {
                context.Response.Headers["Content-Security-Policy"] =
                    "frame-ancestors " + string.Join(' ', frameAncestors);
            }

            activity?.SetTag(ContentPublicationTelemetry.TagRevision, resolved.Revision);
            activity?.SetTag(ContentPublicationTelemetry.TagDependencyCount, resolved.Dependencies.Count);
            return Results.Json(view, ContentPublicationJsonContext.Default.PublishedArtifactView);
        }
        catch (ContentPublicationException ex)
        {
            return MapError(context, ex);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional broad catch: this is the request-handling boundary for the published-artifact
        // read endpoint (after the more specific ContentPublicationException case above); the
        // failure is logged and mapped to a generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ContentPublicationEndpointsLog.EndpointFailed(logger, "published.read", ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "An internal error occurred while reading the published artifact.");
        }
    }

    private enum RouteAccessMode
    {
        Direct,
        PublicLink,
    }

    // A non-active version may be read through an opened route only if that version was itself
    // published publicly or was active when the route was opened, or by its owner.
    private static async Task<bool> IsHistoricalVersionExposedAsync(
        HttpContext context,
        (ContentPublicationRouteState Route, ContentPublicationVersion Version) target,
        RouteAccessMode accessMode)
    {
        var (route, resolved) = target;
        if (string.Equals(resolved.VersionId, route.ActiveVersionId, StringComparison.Ordinal))
        {
            return true;
        }

        if (accessMode == RouteAccessMode.Direct && IsPublicationOwner(context, resolved))
        {
            return true;
        }

        if (resolved.Policy.Visibility == ContentPublicationVisibility.Public || resolved.Policy.Share.AllowAnonymous)
        {
            return true;
        }

        var store = context.RequestServices.GetService<IContentPublicationStore>();
        if (store is null)
        {
            return false;
        }

        var events = await store.ListEventsAsync(route.PublicationId, 1_000, context.RequestAborted).ConfigureAwait(false);
        return events.Any(e =>
            string.Equals(e.VersionId, resolved.VersionId, StringComparison.Ordinal)
            && string.Equals(e.Detail, "public", StringComparison.Ordinal));
    }

    private static IResult? RequireRouteAccess(
        HttpContext context,
        ContentPublicationPolicy policy,
        ContentPublicationVersion? activeVersion)
    {
        if (policy.Visibility == ContentPublicationVisibility.Public || policy.Share.AllowAnonymous)
        {
            return null;
        }

        if (IsPublicationOwner(context, activeVersion))
        {
            return null;
        }

        if (policy.Visibility == ContentPublicationVisibility.Organization)
        {
            return AccessPolicyHelpers.RequireAccess(context, policy.Access ?? new AccessPolicy(), null, AccessScope.Read);
        }

        if (policy.Access is { } access && HasExplicitReadGrant(access))
        {
            return AccessPolicyHelpers.RequireAccess(context, access, null, AccessScope.Read);
        }

        return context.User.Identity?.IsAuthenticated == true
            ? StandardErrorHelpers.CreateForbidden(context, AccessPolicyHelpers.AccessForbiddenMessage)
            : StandardErrorHelpers.CreateUnauthorized(context, AccessPolicyHelpers.AuthRequiredMessage);
    }

    private static bool IsPublicationOwner(HttpContext context, ContentPublicationVersion? activeVersion)
    {
        if (activeVersion is null)
        {
            return false;
        }

        var actor = ConsolePrincipal.ResolveActorId(context.User);
        return !string.IsNullOrWhiteSpace(actor)
            && string.Equals(actor, activeVersion.CreatedBy, StringComparison.Ordinal);
    }

    private static bool HasExplicitReadGrant(AccessPolicy access)
        => access.AllowAnonymous || access.AllowedRoles is { Length: > 0 };

    private static bool RequiresOwnerGate(ContentPublicationPolicy policy)
        => policy.Visibility is not ContentPublicationVisibility.Public and not ContentPublicationVisibility.Organization
            && !policy.Share.AllowAnonymous;

    private static bool IsEmbedRequestAuthorized(HttpRequest request, ContentEmbedPolicy embed)
    {
        if (!embed.AllowEmbedding)
        {
            return false;
        }

        if (embed.AllowedOrigins is not { Count: > 0 } allowedOrigins)
        {
            return true;
        }

        if (!TryResolveRequestOrigin(request, out var requestOrigin))
        {
            return false;
        }

        return allowedOrigins.Any(allowedOrigin =>
            TryNormalizeOrigin(allowedOrigin, out var normalizedAllowed)
            && string.Equals(normalizedAllowed, requestOrigin, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryResolveRequestOrigin(HttpRequest request, out string? origin)
    {
        var originHeader = request.Headers[OriginHeaderName].ToString();
        if (!string.IsNullOrWhiteSpace(originHeader))
        {
            return TryNormalizeOrigin(originHeader, out origin);
        }

        var referer = request.Headers[RefererHeaderName].ToString();
        if (Uri.TryCreate(referer, UriKind.Absolute, out var refererUri))
        {
            origin = NormalizeOrigin(refererUri);
            return true;
        }

        origin = null;
        return false;
    }

    private static bool TryNormalizeOrigin(string? value, out string? origin)
    {
        origin = null;
        var candidate = value?.Trim();
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        if (string.Equals(candidate, NullOrigin, StringComparison.OrdinalIgnoreCase))
        {
            origin = NullOrigin;
            return true;
        }

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        origin = NormalizeOrigin(uri);
        return true;
    }

    private static string NormalizeOrigin(Uri uri)
    {
        var builder = new UriBuilder(uri.Scheme.ToLowerInvariant(), uri.Host.ToLowerInvariant());
        if (!uri.IsDefaultPort)
        {
            builder.Port = uri.Port;
        }

        return builder.Uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
    }

    private static IResult MapError(HttpContext context, ContentPublicationException ex) => ex.StatusCode switch
    {
        StatusCodes.Status404NotFound => StandardErrorHelpers.CreateNotFound(context, ex.Message),
        StatusCodes.Status409Conflict => StandardErrorHelpers.CreateConflict(context, ex.Message),
        StatusCodes.Status503ServiceUnavailable => StandardErrorHelpers.CreateServiceUnavailable(context, ex.Message),
        _ => StandardErrorHelpers.CreateBadRequest(context, ex.Message),
    };
}

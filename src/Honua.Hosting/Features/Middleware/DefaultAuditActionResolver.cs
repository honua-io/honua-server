// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.AuditLog.Abstractions;

namespace Honua.Infrastructure.Middleware;

// Named routes here classify explicit authentication and authorization actions.
internal sealed class DefaultAuditActionResolver : IAuditActionResolver
{
    private const string AdminRoutePrefix = "/api/v{version:apiversion}/admin";
    private const string ConsoleRoutePrefix = "/api/v{version:apiversion}/console";
    private const string EnrichRoutePrefix = "/api/enrich/datasets";
    private const string GenericAdminResourceType = "admin";

    // Mutating HTTP methods. GET/HEAD/OPTIONS/TRACE never imply a state change and
    // are only audited via the failure path (401/403) handled by the middleware.
    private static readonly FrozenSet<string> MutatingMethods =
        new[] { "POST", "PUT", "PATCH", "DELETE" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // Explicit, named routes that need a more specific classification than the
    // admin-prefix fallback — security-sensitive authentication routes.
    private static readonly FrozenDictionary<string, AuditActionDescriptor> NamedRoutes = BuildNamedRoutes();

    public static bool IsGenericAdminAction(AuditActionDescriptor descriptor)
        => string.Equals(descriptor.ResourceType, GenericAdminResourceType, StringComparison.Ordinal);

    public AuditActionDescriptor? Resolve(string httpMethod, string? routePattern)
    {
        if (string.IsNullOrWhiteSpace(httpMethod) || string.IsNullOrWhiteSpace(routePattern))
        {
            return null;
        }

        var normalizedPattern = Normalize(routePattern);
        var key = $"{httpMethod.ToUpperInvariant()} {normalizedPattern}";

        if (NamedRoutes.TryGetValue(key, out var descriptor))
        {
            return descriptor;
        }

        // Admin control-plane fallback: every mutating request under the admin
        // prefix is an administrative action. This keeps "all admin API
        // operations emit audit events" true without per-endpoint wiring.
        if (MutatingMethods.Contains(httpMethod) &&
            (normalizedPattern.StartsWith(AdminRoutePrefix, StringComparison.Ordinal)
             || normalizedPattern.StartsWith(ConsoleRoutePrefix, StringComparison.Ordinal)
             || normalizedPattern.StartsWith(EnrichRoutePrefix, StringComparison.Ordinal)))
        {
            return new AuditActionDescriptor
            {
                EventType = AuditEventType.AdminAction,
                Action = $"admin.{httpMethod.ToLowerInvariant()}",
                ResourceType = GenericAdminResourceType,
            };
        }

        return null;
    }

    // Route templates can carry route constraints/casing that vary by registration
    // site (e.g. "{version:apiVersion}"). Lower-case + trim trailing slash so the
    // matrix table can use a single canonical form.
    private static string Normalize(string routePattern)
    {
        var trimmed = routePattern.Trim();
        if (trimmed.Length > 1 && trimmed.EndsWith('/'))
        {
            trimmed = trimmed[..^1];
        }

        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        return trimmed.ToLowerInvariant();
    }

    private static FrozenDictionary<string, AuditActionDescriptor> BuildNamedRoutes()
    {
        var authLogin = new AuditActionDescriptor
        {
            EventType = AuditEventType.Authentication,
            Action = "auth.login",
            ResourceType = "session",
        };

        // Token issuance via the OAuth client-credentials / password endpoints is
        // also a login for forensic purposes.
        var authToken = new AuditActionDescriptor
        {
            EventType = AuditEventType.Authentication,
            Action = "auth.token.issue",
            ResourceType = "session",
        };

        var pairs = new Dictionary<string, AuditActionDescriptor>(StringComparer.Ordinal);

        void Add(string method, string pattern, AuditActionDescriptor descriptor)
            => pairs[$"{method} {Normalize(pattern)}"] = descriptor;

        // -- Security-sensitive authentication operations --
        // Admin OIDC backend-assisted login (authorization-code -> token exchange).
        Add("POST", "/api/v{version:apiVersion}/admin/auth/providers/{providerKey}/token", authLogin);

        // First-party OAuth token endpoints (api-key / client-credentials issuance).
        Add("POST", "/oauth/token", authToken);
        Add("POST", "/sharing/rest/oauth2/token", authToken);

        // ArcGIS-compatible portal token issuance. Both routes are anonymous and answer an
        // unusable credential with 400, so neither the admin-prefix fallback nor the
        // middleware's 401/403 branch would classify them — they need explicit rows.
        // Only the path is recorded, never the query string that the GET form carries
        // credentials in.
        Add("POST", "/sharing/rest/generateToken", authToken);
        Add("GET", "/sharing/rest/generateToken", authToken);

        // Console and enrichment mutations are outside the /admin prefix. Named
        // rows keep the action specific (the prefix fallback would only record
        // admin.{method}) and still emit AuditEventType.AdminAction.
        Add("PUT", "/api/v{version:apiVersion}/console/content/{id}/share/access",
            ControlPlane("console.share.access.update", "console-share"));
        Add("POST", "/api/v{version:apiVersion}/console/content/{id}/share/link",
            ControlPlane("console.share.link.mint", "console-share"));
        Add("DELETE", "/api/v{version:apiVersion}/console/content/{id}/share/link/{tokenId}",
            ControlPlane("console.share.link.revoke", "console-share"));
        Add("PUT", "/api/v{version:apiVersion}/console/content/{id}/share/embed",
            ControlPlane("console.share.embed.update", "console-share"));
        Add("POST", "/api/v{version:apiVersion}/console/content/{id}/share/embed",
            ControlPlane("console.share.embed.mint", "console-share"));
        Add("POST", "/api/v{version:apiVersion}/console/content",
            ControlPlane("console.content.create", "console-content"));
        Add("PUT", "/api/v{version:apiVersion}/console/content/{id}",
            ControlPlane("console.content.update", "console-content"));
        Add("PATCH", "/api/v{version:apiVersion}/console/content/{id}",
            ControlPlane("console.content.update", "console-content"));
        Add("DELETE", "/api/v{version:apiVersion}/console/content/{id}",
            ControlPlane("console.content.delete", "console-content"));
        Add("PUT", "/api/v{version:apiVersion}/console/content/{id}/open-data",
            ControlPlane("console.open-data.update", "console-open-data"));
        Add("POST", "/api/v{version:apiVersion}/console/content/{id}/open-data/stac/publish",
            ControlPlane("console.open-data.stac.publish", "console-open-data"));
        Add("DELETE", "/api/v{version:apiVersion}/console/content/{id}/open-data/stac",
            ControlPlane("console.open-data.stac.delete", "console-open-data"));
        Add("POST", "/api/enrich/datasets",
            ControlPlane("enrich.dataset.create", "enrichment-dataset"));
        Add("PUT", "/api/enrich/datasets/{id}",
            ControlPlane("enrich.dataset.update", "enrichment-dataset"));
        Add("DELETE", "/api/enrich/datasets/{id}",
            ControlPlane("enrich.dataset.delete", "enrichment-dataset"));

        AddStudioContentRoutes(pairs);

        return pairs.ToFrozenDictionary(StringComparer.Ordinal);
    }

    // Studio maps and apps change outside the admin prefix; each content mutation is recorded with its actor
    // and the request path that carries the draft, item or map id.
    private static void AddStudioContentRoutes(Dictionary<string, AuditActionDescriptor> pairs)
    {
        void Add(string method, string pattern, AuditActionDescriptor descriptor)
            => pairs[$"{method} {Normalize(pattern)}"] = descriptor;

        Add("POST", "/api/v{version:apiVersion}/studio/maps/generate",
            ControlPlane("studio.map.create", "studio-map"));
        Add("POST", "/api/v{version:apiVersion}/studio/apps/generate",
            ControlPlane("studio.app.create", "studio-app"));
        Add("DELETE", "/api/v{version:apiVersion}/studio/{kind}/{id:guid}",
            ControlPlane("studio.content.delete", "studio-content"));
        Add("POST", "/api/v{version:apiVersion}/studio/package-drafts",
            ControlPlane("studio.draft.create", "studio-draft"));
        Add("PUT", "/api/v{version:apiVersion}/studio/package-drafts/{draftId:guid}",
            ControlPlane("studio.draft.save", "studio-draft"));
        Add("DELETE", "/api/v{version:apiVersion}/studio/package-drafts/{draftId:guid}",
            ControlPlane("studio.draft.delete", "studio-draft"));
        Add("POST", "/api/v{version:apiVersion}/studio/drafts/{draftId:guid}/revisions/{generation:long}/restore",
            ControlPlane("studio.draft.restore", "studio-draft"));
        Add("POST", "/api/v{version:apiVersion}/studio/package-drafts/{draftId:guid}/content-versions",
            ControlPlane("studio.version.save", "studio-version"));
        Add("POST", "/api/v{version:apiVersion}/studio/content-items/{itemId:guid}/versions/{versionId:guid}/reopen",
            ControlPlane("studio.version.reopen", "studio-version"));
        Add("POST", "/api/v{version:apiVersion}/studio/content-items/{itemId:guid}/versions/{versionId:guid}/publish-requests",
            ControlPlane("studio.publish.request", "studio-content"));
        Add("POST", "/api/v{version:apiVersion}/studio/content-items/{itemId:guid}/rollback-requests",
            ControlPlane("studio.rollback.request", "studio-content"));
    }

    private static AuditActionDescriptor ControlPlane(string action, string resourceType) => new()
    {
        EventType = AuditEventType.AdminAction,
        Action = action,
        ResourceType = resourceType,
    };
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Infrastructure.Middleware;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class DefaultAuditActionResolverTests
{
    private readonly DefaultAuditActionResolver _resolver = new();

    [Theory]
    [InlineData("POST", "/api/v{version:apiVersion}/admin/connections")]
    [InlineData("PUT", "/api/v{version:apiVersion}/admin/connections/{id}")]
    [InlineData("PATCH", "/api/v{version:apiVersion}/admin/users/{id}")]
    [InlineData("DELETE", "/api/v{version:apiVersion}/admin/roles/{id}")]
    public void Resolve_AdminMutation_ReturnsAdminActionDescriptor(string method, string route)
    {
        var descriptor = _resolver.Resolve(method, route);

        descriptor.Should().NotBeNull();
        descriptor!.EventType.Should().Be(AuditEventType.AdminAction);
        descriptor.ResourceType.Should().Be("admin");
        descriptor.Action.Should().Be($"admin.{method.ToLowerInvariant()}");
    }

    [Theory]
    [InlineData("GET", "/api/v{version:apiVersion}/admin/connections/{id}")]
    [InlineData("HEAD", "/api/v{version:apiVersion}/admin/config")]
    [InlineData("OPTIONS", "/api/v{version:apiVersion}/admin/config")]
    public void Resolve_AdminRead_ReturnsNull(string method, string route)
    {
        _resolver.Resolve(method, route).Should().BeNull();
    }

    [UnitTheory]
    [InlineData("PUT", "/api/v{version:apiVersion}/console/content/{id}/share/access")]
    [InlineData("POST", "/api/v{version:apiVersion}/console/content/{id}/share/link")]
    [InlineData("PATCH", "/api/v{version:apiVersion}/console/content/{id}")]
    [InlineData("DELETE", "/api/enrich/datasets/{id}")]
    public void SRV_INF_010_ControlPlaneMutation_ReturnsAuditDescriptor(string method, string route)
    {
        var descriptor = _resolver.Resolve(method, route);

        descriptor.Should().NotBeNull();
        descriptor!.EventType.Should().Be(AuditEventType.AdminAction);
    }

    [UnitTheory]
    [InlineData("PUT", "/api/v{version:apiVersion}/console/content/{id}/share/access", "console.share.access.update")]
    [InlineData("POST", "/api/v{version:apiVersion}/console/content/{id}/share/link", "console.share.link.mint")]
    [InlineData("DELETE", "/api/v{version:apiVersion}/console/content/{id}/share/link/{tokenId}", "console.share.link.revoke")]
    [InlineData("POST", "/api/v{version:apiVersion}/console/content/{id}/share/embed", "console.share.embed.mint")]
    [InlineData("PUT", "/api/v{version:apiVersion}/console/content/{id}/share/embed", "console.share.embed.update")]
    [InlineData("POST", "/api/v{version:apiVersion}/console/content", "console.content.create")]
    [InlineData("PUT", "/api/v{version:apiVersion}/console/content/{id}", "console.content.update")]
    [InlineData("PATCH", "/api/v{version:apiVersion}/console/content/{id}", "console.content.update")]
    [InlineData("DELETE", "/api/v{version:apiVersion}/console/content/{id}", "console.content.delete")]
    [InlineData("PUT", "/api/v{version:apiVersion}/console/content/{id}/open-data", "console.open-data.update")]
    [InlineData("POST", "/api/v{version:apiVersion}/console/content/{id}/open-data/stac/publish", "console.open-data.stac.publish")]
    [InlineData("DELETE", "/api/v{version:apiVersion}/console/content/{id}/open-data/stac", "console.open-data.stac.delete")]
    [InlineData("POST", "/api/enrich/datasets", "enrich.dataset.create")]
    [InlineData("PUT", "/api/enrich/datasets/{id}", "enrich.dataset.update")]
    [InlineData("DELETE", "/api/enrich/datasets/{id}", "enrich.dataset.delete")]
    public void SRV_INF_010_NamedControlPlaneMutation_UsesResourceSpecificAction(string method, string route, string action)
    {
        var descriptor = _resolver.Resolve(method, route);

        descriptor.Should().NotBeNull();
        descriptor!.EventType.Should().Be(AuditEventType.AdminAction);
        descriptor.Action.Should().Be(action);
        descriptor.AuditOnSuccess.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("POST", "/api/v{version:apiVersion}/studio/maps/generate", "studio.map.create")]
    [InlineData("DELETE", "/api/v{version:apiVersion}/studio/{kind}/{id:guid}", "studio.content.delete")]
    [InlineData("POST", "/api/v{version:apiVersion}/studio/package-drafts", "studio.draft.create")]
    [InlineData("PUT", "/api/v{version:apiVersion}/studio/package-drafts/{draftId:guid}", "studio.draft.save")]
    [InlineData("DELETE", "/api/v{version:apiVersion}/studio/package-drafts/{draftId:guid}", "studio.draft.delete")]
    [InlineData("POST", "/api/v{version:apiVersion}/studio/package-drafts/{draftId:guid}/content-versions", "studio.version.save")]
    [InlineData("POST", "/api/v{version:apiVersion}/studio/content-items/{itemId:guid}/versions/{versionId:guid}/publish-requests", "studio.publish.request")]
    public void Resolve_StudioContentMutation_IsAuditedOnSuccess(string method, string route, string action)
    {
        var descriptor = _resolver.Resolve(method, route);

        descriptor.Should().NotBeNull();
        descriptor!.Action.Should().Be(action);
        descriptor.AuditOnSuccess.Should().BeTrue();
    }

    [UnitTest]
    public void Resolve_StudioRead_ReturnsNull()
    {
        _resolver.Resolve("GET", "/api/v{version:apiVersion}/studio/package-drafts/{draftId:guid}").Should().BeNull();
    }

    [Fact]
    public void Resolve_AdminLoginTokenExchange_ReturnsAuthenticationDescriptor()
    {
        var descriptor = _resolver.Resolve(
            "POST",
            "/api/v{version:apiVersion}/admin/auth/providers/{providerKey}/token");

        descriptor.Should().NotBeNull();
        descriptor!.EventType.Should().Be(AuditEventType.Authentication);
        descriptor.Action.Should().Be("auth.login");
        descriptor.ResourceType.Should().Be("session");
    }

    [Theory]
    [InlineData("/oauth/token")]
    [InlineData("/sharing/rest/oauth2/token")]
    public void Resolve_OAuthTokenIssuance_ReturnsAuthenticationDescriptor(string route)
    {
        var descriptor = _resolver.Resolve("POST", route);

        descriptor.Should().NotBeNull();
        descriptor!.EventType.Should().Be(AuditEventType.Authentication);
        descriptor.Action.Should().Be("auth.token.issue");
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("GET")]
    public void Resolve_PortalTokenIssuance_ReturnsAuthenticationDescriptor(string method)
    {
        var descriptor = _resolver.Resolve(method, "/sharing/rest/generateToken");

        descriptor.Should().NotBeNull();
        descriptor!.EventType.Should().Be(AuditEventType.Authentication);
        descriptor.Action.Should().Be("auth.token.issue");
        descriptor.ResourceType.Should().Be("session");
        descriptor.AuditOnSuccess.Should().BeTrue(
            "issuing a portal token is recorded on success as well as on failure");
    }

    [Theory]
    [InlineData("GET", "/rest/services/{serviceId}/FeatureServer/{layerId:int}/query")]
    [InlineData("POST", "/ogc/features/collections/{collectionId}/items")]
    [InlineData("GET", "/healthz/live")]
    [InlineData("GET", "/odata/Layers")]
    public void Resolve_NonAuditedRoute_ReturnsNull(string method, string route)
    {
        _resolver.Resolve(method, route).Should().BeNull();
    }

    [Theory]
    [InlineData("POST", "/rest/services/{serviceId}/FeatureServer/{layerId:int}/deleteFeatures")]
    [InlineData("POST", "/rest/services/{serviceId}/FeatureServer/{layerId:int}/applyEdits")]
    [InlineData("DELETE", "/ogc/features/collections/{collectionId}/items/{featureId}")]
    public void Resolve_DestructiveFeatureWrite_ReturnsNull_EmittedByWriterDecorator(string method, string route)
    {
        // Destructive feature writes are intentionally NOT resolved by the route
        // resolver; they are emitted at the shared IFeatureWriter boundary so that
        // single-endpoint protocols (WFS-T, gRPC) are covered uniformly.
        _resolver.Resolve(method, route).Should().BeNull();
    }

    [Theory]
    [InlineData("", "/api/v1/admin/config")]
    [InlineData("POST", null)]
    [InlineData("POST", "")]
    public void Resolve_MissingInputs_ReturnsNull(string? method, string? route)
    {
        _resolver.Resolve(method!, route).Should().BeNull();
    }

    [Fact]
    public void Resolve_AdminRoute_IsCaseInsensitiveOnRouteConstraints()
    {
        // apiVersion constraint casing must not affect prefix matching.
        var descriptor = _resolver.Resolve("DELETE", "/api/v{version:APIVERSION}/admin/scenes/{id}");

        descriptor.Should().NotBeNull();
        descriptor!.EventType.Should().Be(AuditEventType.AdminAction);
    }
}

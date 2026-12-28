// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Console.Publications;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Query)]
public sealed class PublishedRouteEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;
    private HttpClient _adminClient = null!;
    private HttpClient _anonymousClient = null!;

    public PublishedRouteEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IContentPublicationStore>();
                services.AddSingleton<IContentPublicationStore, InMemoryContentPublicationStore>();
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _adminClient = _fixture.CreateAdminClient();
        _anonymousClient = _fixture.CreateClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task PublicVisibility_AnonymousRead_ReturnsClientSafeView()
    {
        var detail = await PublishAsync("public-map", ContentPublicationKind.Map);
        await SetVisibilityPublicAsync(detail.Route.PublicationId);

        var response = await _anonymousClient.GetAsync("/api/v1/published/public-map");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = await DeserializeAsync(response, ContentPublicationJsonContext.Default.PublishedArtifactView);
        view!.RouteSlug.Should().Be("public-map");
        view.Kind.Should().Be(ContentPublicationKind.Map);
        view.Visibility.Should().Be(ContentPublicationVisibility.Public);
        view.Revision.Should().Be(1);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task PrivateVisibility_AnonymousRead_ReturnsUnauthorized()
    {
        await PublishAsync("private-map", ContentPublicationKind.Map);

        var response = await _anonymousClient.GetAsync("/api/v1/published/private-map");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task VisibilityRestrictedByAnotherTask_AnonymousRead_IsRefusedOnTheNextRequest()
    {
        var detail = await PublishAsync("withdrawn-map", ContentPublicationKind.Map);
        await SetVisibilityPublicAsync(detail.Route.PublicationId);
        (await _anonymousClient.GetAsync("/api/v1/published/withdrawn-map")).StatusCode.Should().Be(HttpStatusCode.OK);

        // Another task writes the shared store without reaching this task's caches.
        await _fixture.GetService<IContentPublicationService>().UpdatePolicyAsync(
            detail.Route.PublicationId,
            new UpdatePublicationPolicyRequest { Visibility = ContentPublicationVisibility.Private },
            WebAppFixture.SharedAdminActorId,
            correlationId: null);

        var response = await _anonymousClient.GetAsync("/api/v1/published/withdrawn-map");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task PrivateVisibility_OwnerRead_ReturnsClientSafeView()
    {
        await PublishAsAsync(WebAppFixture.SharedAdminActorId, "owner-private-map", ContentPublicationKind.Map);

        var response = await _adminClient.GetAsync("/api/v1/published/owner-private-map");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var view = await DeserializeAsync(response, ContentPublicationJsonContext.Default.PublishedArtifactView);
        view!.RouteSlug.Should().Be("owner-private-map");
        view.Visibility.Should().Be(ContentPublicationVisibility.Private);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task PrivateVisibility_AuthenticatedNonOwnerRead_ReturnsForbidden()
    {
        await PublishAsAsync("owner-user", "non-owner-private-map", ContentPublicationKind.Map);

        var response = await _adminClient.GetAsync("/api/v1/published/non-owner-private-map");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task UnknownSlug_ReturnsNotFound()
    {
        var response = await _anonymousClient.GetAsync("/api/v1/published/does-not-exist");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task PublicLink_AuthorizesAnonymousRead_AndDeniesWrongToken()
    {
        var detail = await PublishAsync("linked-map", ContentPublicationKind.Map);
        var linkResult = await UpdatePolicyAsync(detail.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            CreatePublicLink = new ContentPublicLinkRequest { Label = "share", Token = "link-token-abcdef01" },
        });
        var linkId = linkResult.CreatedPublicLinkId;

        var authorized = await _anonymousClient.GetAsync($"/api/v1/published/linked-map?link={linkId}&token=link-token-abcdef01");
        authorized.StatusCode.Should().Be(HttpStatusCode.OK);

        var wrongToken = await _anonymousClient.GetAsync($"/api/v1/published/linked-map?link={linkId}&token=wrong");
        wrongToken.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications")]
    [Endpoint("GET /api/v1/console/publications/{publicationId}")]
    [Endpoint("GET /api/v1/console/publications/{publicationId}/versions/{versionSelector}")]
    [Endpoint("PATCH /api/v1/console/publications/{publicationId}/policy")]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task PublicLinkWithoutToken_IdIsForAFullAdministrator_WhoCanRevokeIt()
    {
        var publicationId = (await PublishAsync("open-link-map", ContentPublicationKind.Map)).Route.PublicationId;
        var linkId = (await UpdatePolicyAsync(publicationId, new UpdatePublicationPolicyRequest
        {
            CreatePublicLink = new ContentPublicLinkRequest { Label = "open-link" },
        })).CreatedPublicLinkId!;
        // The new version keeps a copy of the route policy.
        await RepublishAsync(publicationId, new RepublishContentRequest { Title = "open-link-map" });
        using var reader = await HumanApprovedOperation.CreateKeyClientAsync(_fixture, ["admin:read"]);

        foreach (var path in new[] { "", $"/{publicationId}", $"/{publicationId}/versions/2" })
        {
            (await ReadPublicationsAsync(_adminClient, path)).Should().Contain(linkId, path);
            (await ReadPublicationsAsync(reader, path)).Should().Contain("open-link").And.Contain("expiresAt")
                .And.Contain("\"revoked\":false").And.NotContain(linkId, path);
        }

        (await ReadLinkAsync(_adminClient, publicationId)).LinkId.Should().Be(linkId);
        (await ReadLinkAsync(reader, publicationId)).LinkId.Should().BeNull();

        var link = $"/api/v1/published/open-link-map?link={linkId}";
        (await _anonymousClient.GetAsync(link)).StatusCode.Should().Be(HttpStatusCode.OK);
        await UpdatePolicyAsync(publicationId, new UpdatePublicationPolicyRequest { RevokePublicLinkId = linkId });
        (await _anonymousClient.GetAsync(link)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task Embed_DeniedWhenNotAllowedOrOriginMismatched_AndAllowedForAllowedOrigin()
    {
        var detail = await PublishAsync("embed-map", ContentPublicationKind.Map);
        await SetVisibilityPublicAsync(detail.Route.PublicationId);

        var denied = await _anonymousClient.GetAsync("/api/v1/published/embed-map?embed=true");
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await UpdatePolicyAsync(detail.Route.PublicationId, new UpdatePublicationPolicyRequest
        {
            Embed = new ContentEmbedPolicy { AllowEmbedding = true, AllowedOrigins = ["https://app.example"], FrameAncestors = ["https://app.example"] },
        });

        using var wrongOrigin = new HttpRequestMessage(HttpMethod.Get, "/api/v1/published/embed-map?embed=true");
        wrongOrigin.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        var originDenied = await _anonymousClient.SendAsync(wrongOrigin);
        originDenied.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var allowedOrigin = new HttpRequestMessage(HttpMethod.Get, "/api/v1/published/embed-map?embed=true");
        allowedOrigin.Headers.TryAddWithoutValidation("Origin", "https://app.example");
        var allowed = await _anonymousClient.SendAsync(allowedOrigin);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task GeneratedApp_ReopenOlderRevision_AfterRouteMoved_ReturnsThatRevision()
    {
        var detail = await PublishAppAsync("demo-app", "manifest-v1", "bundle-v1");
        await SetVisibilityPublicAsync(detail.Route.PublicationId);

        // Republish to v2 with a new manifest; the active route now points at v2.
        await RepublishAsync(detail.Route.PublicationId, new RepublishContentRequest { AppManifestId = "manifest-v2", AppBundleArtifactId = "bundle-v2" });

        // Active read sees v2.
        var active = await DeserializeAsync(
            await _anonymousClient.GetAsync("/api/v1/published/demo-app"),
            ContentPublicationJsonContext.Default.PublishedArtifactView);
        active!.Revision.Should().Be(2);
        active.AppManifestId.Should().Be("manifest-v2");

        // Reopen-by-revision still resolves the immutable v1 manifest.
        var preview = await _anonymousClient.GetAsync("/api/v1/published/demo-app?version=1");
        preview.StatusCode.Should().Be(HttpStatusCode.OK);
        var previewView = await DeserializeAsync(preview, ContentPublicationJsonContext.Default.PublishedArtifactView);
        previewView!.Revision.Should().Be(1);
        previewView.AppManifestId.Should().Be("manifest-v1");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    [Endpoint("POST /api/v1/console/publications")]
    [Endpoint("POST /api/v1/console/publications/{publicationId}/republish")]
    public async Task PublishedMap_ServesTheDocumentOfEachRevision()
    {
        const string original = """{ "version": 8, "name": "original" }""";
        const string revised = """{ "version": 8, "name": "revised" }""";
        var publicationId = (await PublishMapDocumentAsync("document-map", original)).Route.PublicationId;
        await SetVisibilityPublicAsync(publicationId);
        (await ReadDocumentAsync("document-map")).Should().Be(original);

        await RepublishAsync(publicationId, new RepublishContentRequest { ContentPayload = revised });
        (await ReadDocumentAsync("document-map")).Should().Be(revised);
        (await ReadDocumentAsync("document-map?version=1")).Should().Be(original);

        await RepublishAsync(publicationId, new RepublishContentRequest { Title = "Renamed" });
        (await ReadDocumentAsync("document-map")).Should().Be(revised, "a title change must not drop the published document");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/published/{*routeSlug}")]
    public async Task EarlierPrivateVersion_AfterRouteOpened_IsHiddenFromAnonymousButReadableByAdmin()
    {
        const string privatePayload = """{ "version": 8, "name": "private-v1" }""";
        const string publicPayload = """{ "version": 8, "name": "public-v2" }""";
        var id = (await PublishMapDocumentAsync("opened-later", privatePayload)).Route.PublicationId;
        await RepublishAsync(id, new RepublishContentRequest { ContentPayload = publicPayload });
        await SetVisibilityPublicAsync(id);

        (await ReadDocumentAsync("opened-later")).Should().Be(publicPayload);
        (await _anonymousClient.GetAsync("/api/v1/published/opened-later?version=1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _adminClient.GetAsync($"/api/v1/console/publications/{id}/versions/1/document")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<string?> ReadDocumentAsync(string routeAndQuery)
    {
        using var response = await _anonymousClient.GetAsync("/api/v1/published/" + routeAndQuery);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var view = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return view.RootElement.TryGetProperty("contentPayload", out var payload) ? payload.GetString() : null;
    }

    private static async Task<ContentPublicLink> ReadLinkAsync(HttpClient client, string publicationId)
    {
        var body = await ReadPublicationsAsync(client, $"/{publicationId}");
        body.Should().Contain("\"linkId\":");
        var detail = JsonSerializer.Deserialize(body, ContentPublicationJsonContext.Default.ContentPublicationDetail)!;
        return detail.Route.Policy.PublicLink.Links.Should().ContainSingle().Subject;
    }

    private static async Task<string> ReadPublicationsAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync("/api/v1/console/publications" + path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private async Task RepublishAsync(string publicationId, RepublishContentRequest request)
    {
        var body = JsonSerializer.Serialize(request, ContentPublicationJsonContext.Default.RepublishContentRequest);
        using var response = await _adminClient.PostAsync($"/api/v1/console/publications/{publicationId}/republish", JsonContent(body));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private Task<ContentPublicationDetail> PublishAsync(string slug, ContentPublicationKind kind)
        => PostPublicationAsync(new PublishContentRequest { Kind = kind, RouteSlug = slug, Title = slug });

    private Task<ContentPublicationDetail> PublishAppAsync(string slug, string manifestId, string bundleId)
        => PostPublicationAsync(new PublishContentRequest
        {
            Kind = ContentPublicationKind.App,
            RouteSlug = slug,
            Title = slug,
            AppManifestId = manifestId,
            AppBundleArtifactId = bundleId
        });

    private Task<ContentPublicationDetail> PublishMapDocumentAsync(string slug, string contentPayload)
        => PostPublicationAsync(
            new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = slug, Title = slug, ContentPayload = contentPayload });

    private async Task<ContentPublicationDetail> PostPublicationAsync(PublishContentRequest request)
    {
        var body = JsonSerializer.Serialize(request, ContentPublicationJsonContext.Default.PublishContentRequest);
        var response = await _adminClient.PostAsync("/api/v1/console/publications", JsonContent(body));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await DeserializeAsync(response, ContentPublicationJsonContext.Default.ContentPublicationDetail))!;
    }

    private async Task<ContentPublicationDetail> PublishAsAsync(
        string actor, string slug, ContentPublicationKind kind, string? manifestId = null, string? bundleId = null)
    {
        var service = _fixture.GetService<IContentPublicationService>();
        return await service.PublishAsync(
            new PublishContentRequest { Kind = kind, RouteSlug = slug, Title = slug, AppManifestId = manifestId, AppBundleArtifactId = bundleId },
            actor,
            correlationId: null);
    }

    private async Task SetVisibilityPublicAsync(string publicationId)
        => await UpdatePolicyAsync(publicationId, new UpdatePublicationPolicyRequest { Visibility = ContentPublicationVisibility.Public });

    private async Task<ContentPublicationPolicyUpdateResponse> UpdatePolicyAsync(string publicationId, UpdatePublicationPolicyRequest request)
    {
        var body = JsonSerializer.Serialize(request, ContentPublicationJsonContext.Default.UpdatePublicationPolicyRequest);
        var response = await _adminClient.PatchAsync($"/api/v1/console/publications/{publicationId}/policy", JsonContent(body));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await DeserializeAsync(response, ContentPublicationJsonContext.Default.ContentPublicationPolicyUpdateResponse))!;
    }

    private static StringContent JsonContent(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var payload = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize(payload, typeInfo);
    }
}

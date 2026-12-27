// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Publishing.Content.Abstractions;
using Honua.Core.Features.Publishing.Content.Domain;
using Honua.Core.Features.Publishing.Content.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Console.Publications;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class ContentPublicationEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public ContentPublicationEndpointsTests()
    {
        _fixture = new WebAppFixture()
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
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    [Endpoint("GET /api/v1/console/publications/{publicationId}")]
    public async Task Publish_ThenGet_ReturnsDurableImmutableVersionAndActiveRoute()
    {
        var detail = await PublishAsync("Quarterly Map", ContentPublicationKind.Map, payload: "content-v1");

        detail.Route.RouteSlug.Should().Be("quarterly-map");
        detail.Route.ActiveRevision.Should().Be(1);
        detail.Versions.Should().ContainSingle();

        var get = await _client.GetAsync($"/api/v1/console/publications/{detail.Route.PublicationId}");
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await DeserializeAsync(get, ContentPublicationJsonContext.Default.ContentPublicationDetail);
        fetched!.Route.ActiveVersionId.Should().Be(detail.Route.ActiveVersionId);
        fetched.Versions[0].ContentHash.Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications")]
    public async Task List_EmptyThenAfterPublish_ReturnsOkPageNotMethodNotAllowed()
    {
        var empty = await _client.GetAsync("/api/v1/console/publications");
        empty.StatusCode.Should().Be(HttpStatusCode.OK);
        empty.StatusCode.Should().NotBe(HttpStatusCode.MethodNotAllowed);
        var emptyPage = await DeserializeAsync(empty, ContentPublicationJsonContext.Default.ContentPublicationListResponse);
        emptyPage.Should().NotBeNull();
        emptyPage!.Items.Should().BeEmpty();
        emptyPage.Total.Should().Be(0);
        emptyPage.NextCursor.Should().BeNull();

        var detail = await PublishAsync("Quarterly Map", ContentPublicationKind.Map, payload: "content-v1");
        var listed = await _client.GetAsync("/api/v1/console/publications");
        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await DeserializeAsync(listed, ContentPublicationJsonContext.Default.ContentPublicationListResponse);
        page!.Total.Should().Be(1);
        page.NextCursor.Should().BeNull();
        var item = page.Items.Should().ContainSingle().Subject;
        item.Route.PublicationId.Should().Be(detail.Route.PublicationId);
        item.Route.Lifecycle.Should().Be(ContentPublicationLifecycle.Active);
        item.Versions.Should().ContainSingle().Which.Title.Should().Be("Quarterly Map");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications")]
    public async Task List_WithLimit_ReturnsPagedResults()
    {
        var first = await PublishAsync("Page One", ContentPublicationKind.Map);
        var second = await PublishAsync("Page Two", ContentPublicationKind.Dashboard);
        var third = await PublishAsync("Page Three", ContentPublicationKind.Report);

        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = cursor is null
                ? "/api/v1/console/publications?limit=1"
                : $"/api/v1/console/publications?limit=1&cursor={Uri.EscapeDataString(cursor)}";
            var response = await _client.GetAsync(url);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var page = await DeserializeAsync(response, ContentPublicationJsonContext.Default.ContentPublicationListResponse);
            page.Should().NotBeNull();
            page!.Total.Should().Be(3);
            page.Items.Should().ContainSingle();
            seen.Add(page.Items[0].Route.PublicationId);
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 5);

        pages.Should().Be(3);
        cursor.Should().BeNull();
        seen.Should().BeEquivalentTo(
            [first.Route.PublicationId, second.Route.PublicationId, third.Route.PublicationId]);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications")]
    public async Task List_WithLifecycleFilter_RestrictsThePageAndRejectsUnknownState()
    {
        var detail = await PublishAsync("Active Only", ContentPublicationKind.Map);

        var archived = await _client.GetAsync("/api/v1/console/publications?lifecycle=archived");
        archived.StatusCode.Should().Be(HttpStatusCode.OK);
        var archivedPage = await DeserializeAsync(archived, ContentPublicationJsonContext.Default.ContentPublicationListResponse);
        archivedPage!.Items.Should().BeEmpty();
        archivedPage.Total.Should().Be(0);

        var active = await _client.GetAsync("/api/v1/console/publications?lifecycle=active");
        active.StatusCode.Should().Be(HttpStatusCode.OK);
        var activePage = await DeserializeAsync(active, ContentPublicationJsonContext.Default.ContentPublicationListResponse);
        activePage!.Total.Should().Be(1);
        activePage.Items.Should().ContainSingle().Which.Route.PublicationId.Should().Be(detail.Route.PublicationId);

        var invalid = await _client.GetAsync("/api/v1/console/publications?lifecycle=nope");
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications")]
    [Endpoint("GET /api/v1/console/publications/{publicationId}")]
    public async Task List_WithoutAdmin_ReturnsSameStatusAsItemGet()
    {
        using var unauthenticated = _fixture.CreateClient();
        var list = await unauthenticated.GetAsync("/api/v1/console/publications");
        var item = await unauthenticated.GetAsync($"/api/v1/console/publications/{Guid.NewGuid():D}");

        list.StatusCode.Should().Be(item.StatusCode);
        list.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        list.StatusCode.Should().NotBe(HttpStatusCode.MethodNotAllowed);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_DuplicateSlug_ReturnsConflictWithoutLeakingInternals()
    {
        await PublishAsync("Conflict Map", ContentPublicationKind.Map);

        var body = SerializePublish(new PublishContentRequest { Kind = ContentPublicationKind.Dashboard, RouteSlug = "conflict-map" });
        using var requestContent = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("already claimed");
        AssertNoSensitiveLeak(payload);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_WithEmptyBody_ReturnsBadRequest()
    {
        using var requestContent = JsonContent("null");
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_WithNulCharacterInThePayload_ReturnsBadRequest()
    {
        var body = SerializePublish(new PublishContentRequest { Kind = ContentPublicationKind.Map, RouteSlug = "nul-map", ContentPayload = "before\0after" });
        using var requestContent = JsonContent(body);

        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("/contentPayload");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_WithNumericUndefinedPolicyVisibility_ReturnsBadRequest()
    {
        const string body = """
            {
              "kind": "map",
              "routeSlug": "bad-visibility",
              "policy": {
                "visibility": 999
              }
            }
            """;

        using var requestContent = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("visibility");
        AssertNoSensitiveLeak(payload);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications/{publicationId}")]
    public async Task Get_WithMalformedPublicationId_ReturnsBadRequestWithoutLeakingInternals()
    {
        var response = await _client.GetAsync("/api/v1/console/publications/not-a-guid");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("publicationId must be a valid GUID");
        AssertNoSensitiveLeak(payload);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications/{publicationId}/versions/{versionSelector}")]
    public async Task GetVersion_ByRevisionAndVersionId_ReturnsImmutableVersion_AndRejectsBadSelector()
    {
        var detail = await PublishAsync("Versioned Map", ContentPublicationKind.Map);
        var publicationId = detail.Route.PublicationId;
        var versionId = detail.Route.ActiveVersionId;

        var byRevision = await _client.GetAsync($"/api/v1/console/publications/{publicationId}/versions/1");
        byRevision.StatusCode.Should().Be(HttpStatusCode.OK);

        var byId = await _client.GetAsync($"/api/v1/console/publications/{publicationId}/versions/{versionId}");
        byId.StatusCode.Should().Be(HttpStatusCode.OK);

        var bad = await _client.GetAsync($"/api/v1/console/publications/{publicationId}/versions/not-a-version");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications/{publicationId}/versions/{versionSelector}/document")]
    public async Task GetVersionDocument_ReturnsStoredPayloadHashAndConcurrencyToken_ForAnyVersion()
    {
        const string payloadV1 = """{"format":"honua.report-document.v1","bindings":[],"panels":[]}""";
        const string payloadV2 = """{"format":"honua.report-document.v1","title":"Updated","bindings":[],"panels":[]}""";
        var published = await PublishAsync("Private Report", ContentPublicationKind.Report, payload: payloadV1);
        var publicationId = published.Route.PublicationId;
        var republished = await RepublishPayloadAsync(publicationId, payloadV2);
        var currentEtag = republished.Route.Etag;

        using var docV1Response = await _client.GetAsync($"/api/v1/console/publications/{publicationId}/versions/1/document");
        docV1Response.StatusCode.Should().Be(HttpStatusCode.OK);
        docV1Response.Headers.ETag?.Tag.Should().Be($"\"{currentEtag}\"");
        using var docV1 = JsonDocument.Parse(await docV1Response.Content.ReadAsStringAsync());
        docV1.RootElement.GetProperty("contentPayload").GetString().Should().Be(payloadV1);
        docV1.RootElement.GetProperty("contentHash").GetString().Should().Be(ContentPublicationCrypto.Sha256Hex(payloadV1));
        docV1.RootElement.GetProperty("etag").GetString().Should().Be(currentEtag);
        docV1.RootElement.GetProperty("generation").GetInt64().Should().Be(republished.Route.Generation);
        docV1.RootElement.GetProperty("versionId").GetString().Should().Be(published.Route.ActiveVersionId);
        docV1.RootElement.GetProperty("revision").GetInt64().Should().Be(1);

        using var docV2Response = await _client.GetAsync($"/api/v1/console/publications/{publicationId}/versions/v2/document");
        docV2Response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var docV2 = JsonDocument.Parse(await docV2Response.Content.ReadAsStringAsync());
        docV2.RootElement.GetProperty("contentPayload").GetString().Should().Be(payloadV2);
        docV2.RootElement.GetProperty("revision").GetInt64().Should().Be(2);

        using var missing = await _client.GetAsync($"/api/v1/console/publications/{publicationId}/versions/99/document");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var unauthenticated = _fixture.CreateClient();
        using var denied = await unauthenticated.GetAsync($"/api/v1/console/publications/{publicationId}/versions/1/document");
        denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private async Task<ContentPublicationDetail> RepublishPayloadAsync(string publicationId, string payload)
    {
        var body = JsonSerializer.Serialize(
            new RepublishContentRequest { ContentPayload = payload },
            ContentPublicationJsonContext.Default.RepublishContentRequest);
        using var content = JsonContent(body);
        var response = await _client.PostAsync($"/api/v1/console/publications/{publicationId}/republish", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await DeserializeAsync(response, ContentPublicationJsonContext.Default.ContentPublicationDetail))!;
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications/{publicationId}/republish")]
    [Endpoint("POST /api/v1/console/publications/{publicationId}/rollback")]
    public async Task RepublishThenRollback_MovesRoutePointerAndKeepsHistory()
    {
        var detail = await PublishAsync("Lifecycle Map", ContentPublicationKind.Map, payload: "v1");
        var publicationId = detail.Route.PublicationId;
        var v1Id = detail.Route.ActiveVersionId;

        var republishBody = JsonSerializer.Serialize(
            new RepublishContentRequest { ContentPayload = "v2" },
            ContentPublicationJsonContext.Default.RepublishContentRequest);
        using var republishContent = JsonContent(republishBody);
        var republish = await _client.PostAsync($"/api/v1/console/publications/{publicationId}/republish", republishContent);
        republish.StatusCode.Should().Be(HttpStatusCode.OK);
        var republished = await DeserializeAsync(republish, ContentPublicationJsonContext.Default.ContentPublicationDetail);
        republished!.Route.ActiveRevision.Should().Be(2);

        var rollbackBody = JsonSerializer.Serialize(
            new RollbackContentRequest { TargetRevision = 1 },
            ContentPublicationJsonContext.Default.RollbackContentRequest);
        using var rollbackContent = JsonContent(rollbackBody);
        var rollback = await _client.PostAsync($"/api/v1/console/publications/{publicationId}/rollback", rollbackContent);
        rollback.StatusCode.Should().Be(HttpStatusCode.OK);
        var rolledBack = await DeserializeAsync(rollback, ContentPublicationJsonContext.Default.ContentPublicationDetail);
        rolledBack!.Route.ActiveRevision.Should().Be(1);
        rolledBack.Route.ActiveVersionId.Should().Be(v1Id);
        rolledBack.Route.RollbackTargetVersionId.Should().Be(v1Id);
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/console/publications/{publicationId}/policy")]
    public async Task UpdatePolicy_CreatesPublicLink_ReturnsTokenOnce()
    {
        var detail = await PublishAsync("Policy Map", ContentPublicationKind.Map);
        var publicationId = detail.Route.PublicationId;

        var body = JsonSerializer.Serialize(
            new UpdatePublicationPolicyRequest
            {
                Visibility = ContentPublicationVisibility.Public,
                CreatePublicLink = new ContentPublicLinkRequest { Label = "share", Token = "raw-secret-token" },
            },
            ContentPublicationJsonContext.Default.UpdatePublicationPolicyRequest);

        using var requestContent = JsonContent(body);
        var response = await _client.PatchAsync($"/api/v1/console/publications/{publicationId}/policy", requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await DeserializeAsync(response, ContentPublicationJsonContext.Default.ContentPublicationPolicyUpdateResponse);
        result!.CreatedPublicLinkToken.Should().Be("raw-secret-token");
        result.CreatedPublicLinkId.Should().NotBeNullOrEmpty();
        result.Route.Policy.Visibility.Should().Be(ContentPublicationVisibility.Public);
        // The answer names the link; neither the raw token nor its hash is part of it.
        var link = result.Route.Policy.PublicLink.Links.Should().ContainSingle().Subject;
        link.LinkId.Should().Be(result.CreatedPublicLinkId);
        link.TokenHash.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    [Endpoint("PATCH /api/v1/console/publications/{publicationId}/policy")]
    public async Task UpdatePolicy_OnDefaultPolicyRoute_ChangesVisibilityAndEmbed_Returns200()
    {
        // A publication created with a minimal default policy
        // ({"visibility":"organization"}) leaves the nested policy members (embed/share/
        // service/publicLink) absent from the JSON body, so they deserialize to null. A
        // subsequent minimal policy PATCH that only touches visibility + embed must
        // succeed (200) rather than NRE while dereferencing those nested members.
        const string createBody = """
            {
              "kind": "report",
              "routeSlug": "rpt-smoke",
              "title": "Smoke",
              "contentPayload": "a",
              "policy": { "visibility": "organization" }
            }
            """;

        using var createRequestContent = JsonContent(createBody);
        var createResponse = await _client.PostAsync("/api/v1/console/publications", createRequestContent);
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await DeserializeAsync(createResponse, ContentPublicationJsonContext.Default.ContentPublicationDetail);
        created.Should().NotBeNull();
        var publicationId = created!.Route.PublicationId;

        const string patchBody = """
            {
              "visibility": "public",
              "embed": { "allowEmbedding": false }
            }
            """;

        using var patchRequestContent = JsonContent(patchBody);
        var patchResponse = await _client.PatchAsync(
            $"/api/v1/console/publications/{publicationId}/policy",
            patchRequestContent);

        patchResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await DeserializeAsync(patchResponse, ContentPublicationJsonContext.Default.ContentPublicationPolicyUpdateResponse);
        result.Should().NotBeNull();
        result!.Route.RouteSlug.Should().Be("rpt-smoke");
        result.Route.Policy.Visibility.Should().Be(ContentPublicationVisibility.Public);
        result.Route.Policy.Embed.AllowEmbedding.Should().BeFalse();
        // No public link was created or revoked by this update.
        result.CreatedPublicLinkId.Should().BeNull();
        result.Route.Policy.PublicLink.Links.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/console/publications/{publicationId}/policy")]
    public async Task UpdatePolicy_WithNumericUndefinedVisibility_ReturnsBadRequest()
    {
        var detail = await PublishAsync("Patch Bad Visibility", ContentPublicationKind.Map);

        using var requestContent = JsonContent("""{ "visibility": 999 }""");
        var response = await _client.PatchAsync(
            $"/api/v1/console/publications/{detail.Route.PublicationId}/policy",
            requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var payload = await response.Content.ReadAsStringAsync();
        payload.Should().Contain("visibility");
        AssertNoSensitiveLeak(payload);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_ReportWithUnresolvedPanelAlias_ReturnsFieldAddressableErrors()
    {
        // A report document whose only panel references a binding alias that is not declared, plus a chart
        // panel with no Vega-Lite spec, must be rejected with field-level errors[] addressed by JSON Pointer.
        const string payload = """
            {
              "format": "honua.report-document.v1",
              "title": "Bad Report",
              "bindings": [ { "alias": "incidents", "contentRef": "content:incidents" } ],
              "panels": [ { "title": "Chart", "kind": "chart", "bindingAlias": "missing", "chartSpec": null } ]
            }
            """;

        var body = SerializePublish(new PublishContentRequest
        {
            Kind = ContentPublicationKind.Report,
            RouteSlug = "bad-report",
            Title = "Bad Report",
            ContentPayload = payload,
        });

        using var requestContent = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var responseBody = await response.Content.ReadAsStringAsync();
        AssertNoSensitiveLeak(responseBody);

        using var document = JsonDocument.Parse(responseBody);
        var root = document.RootElement;
        root.TryGetProperty("errors", out var errors).Should().BeTrue("the rejection must carry the field-level errors[] extension");
        errors.ValueKind.Should().Be(JsonValueKind.Array);

        var items = errors.EnumerateArray().ToList();
        items.Should().NotBeEmpty();

        // Every item carries the shared FieldValidationError shape: code, severity, message, and an
        // addressable JSON Pointer path.
        foreach (var item in items)
        {
            item.GetProperty("code").GetString().Should().NotBeNullOrEmpty();
            item.GetProperty("severity").GetString().Should().NotBeNullOrEmpty();
            item.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
            item.GetProperty("path").GetString().Should().NotBeNullOrEmpty();
        }

        var paths = items.Select(i => i.GetProperty("path").GetString()).ToList();
        paths.Should().Contain("/panels/0/bindingAlias");
        paths.Should().Contain("/panels/0/chartSpec");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_ReportWithDuplicateBindingAlias_ReturnsDuplicateError()
    {
        const string payload = """
            {
              "format": "honua.report-document.v1",
              "title": "Dup Report",
              "bindings": [
                { "alias": "incidents", "contentRef": "content:a" },
                { "alias": "incidents", "contentRef": "content:b" }
              ],
              "panels": [
                {
                  "title": "Chart",
                  "kind": "chart",
                  "bindingAlias": "incidents",
                  "chartSpec": { "$schema": "https://vega.github.io/schema/vega-lite/v5.json", "mark": "bar" }
                }
              ]
            }
            """;

        var body = SerializePublish(new PublishContentRequest
        {
            Kind = ContentPublicationKind.Report,
            RouteSlug = "dup-report",
            Title = "Dup Report",
            ContentPayload = payload,
        });

        using var requestContent = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var codes = document.RootElement.GetProperty("errors").EnumerateArray()
            .Select(i => i.GetProperty("code").GetString())
            .ToList();
        codes.Should().Contain("publication.binding.alias.duplicate");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_ValidReportDocument_Succeeds()
    {
        // A well-formed report document (declared binding, referencing chart panel, valid Vega-Lite) passes
        // body validation and publishes — proving the validator is not over-eager.
        const string payload = """
            {
              "format": "honua.report-document.v1",
              "title": "Good Report",
              "bindings": [ { "alias": "incidents", "contentRef": "content:incidents" } ],
              "panels": [
                {
                  "title": "Chart",
                  "kind": "chart",
                  "bindingAlias": "incidents",
                  "chartSpec": { "$schema": "https://vega.github.io/schema/vega-lite/v5.json", "mark": "bar" }
                }
              ]
            }
            """;

        var body = SerializePublish(new PublishContentRequest
        {
            Kind = ContentPublicationKind.Report,
            RouteSlug = "good-report",
            Title = "Good Report",
            ContentPayload = payload,
        });

        using var requestContent = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_MapWithBindingsLikePayload_IsNotBodyValidated()
    {
        // Map/non-report-dashboard kinds carry opaque payloads; the body validator must not reject them even
        // if they happen to look like a bindings/panels document.
        const string payload = """
            { "bindings": [ { "alias": "", "contentRef": "" } ], "panels": [ { "kind": "chart", "bindingAlias": "x" } ] }
            """;

        var body = SerializePublish(new PublishContentRequest
        {
            Kind = ContentPublicationKind.Map,
            RouteSlug = "opaque-map",
            Title = "Opaque Map",
            ContentPayload = payload,
        });

        using var requestContent = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/publications")]
    public async Task Publish_ReportWithWrongTypedBindingsAndPanels_IsRejected()
    {
        // A report document whose bindings/panels members are present but the wrong JSON type must be
        // rejected (not silently treated as opaque), since the document declares the bindings/panels graph.
        const string payload = """{ "format": "honua.report-document.v1", "bindings": {}, "panels": "nope" }""";

        var body = SerializePublish(new PublishContentRequest
        {
            Kind = ContentPublicationKind.Report,
            RouteSlug = "wrong-typed-report",
            Title = "Wrong Typed Report",
            ContentPayload = payload,
        });

        using var requestContent = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var codes = document.RootElement.GetProperty("errors").EnumerateArray()
            .Select(i => i.GetProperty("code").GetString())
            .ToList();
        codes.Should().Contain("publication.bindings.invalid");
        codes.Should().Contain("publication.panels.invalid");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/console/publications/{publicationId}/versions/{versionSelector}/document")]
    public async Task GetVersionDocument_ReadOnlyAdminKey_EnforcesVisibilityAndActiveVersion()
    {
        var store = _fixture.GetService<Honua.Infrastructure.Authentication.IAdminApiKeyStore>();
        var issued = await store.CreateAsync("readonly-pub-doc", ["admin:read"], DateTimeOffset.UtcNow.AddHours(1), "admin", CancellationToken.None);
        using var readOnly = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", issued.Key));
        var detail = await PublishAsync("Doc Guard Map", ContentPublicationKind.Map, payload: """{"version":8}""");
        var id = detail.Route.PublicationId;

        (await readOnly.GetAsync($"/api/v1/console/publications/{id}/versions/1/document")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await _client.GetAsync($"/api/v1/console/publications/{id}/versions/1/document")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await readOnly.GetAsync($"/api/v1/console/publications/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await _client.PatchAsync($"/api/v1/console/publications/{id}/policy", JsonContent("""{"visibility":"public"}"""));
        (await readOnly.GetAsync($"/api/v1/console/publications/{id}/versions/1/document")).StatusCode.Should().Be(HttpStatusCode.OK);

        var repub = JsonSerializer.Serialize(new RepublishContentRequest { ContentPayload = """{"version":8,"v":2}""" }, ContentPublicationJsonContext.Default.RepublishContentRequest);
        (await _client.PostAsync($"/api/v1/console/publications/{id}/republish", JsonContent(repub))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await readOnly.GetAsync($"/api/v1/console/publications/{id}/versions/1/document")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await readOnly.GetAsync($"/api/v1/console/publications/{id}/versions/2/document")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<ContentPublicationDetail> PublishAsync(string title, ContentPublicationKind kind, string? payload = null)
    {
        var body = SerializePublish(new PublishContentRequest { Kind = kind, Title = title, ContentPayload = payload });
        using var content = JsonContent(body);
        var response = await _client.PostAsync("/api/v1/console/publications", content);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var detail = await DeserializeAsync(response, ContentPublicationJsonContext.Default.ContentPublicationDetail);
        detail.Should().NotBeNull();
        return detail!;
    }

    private static string SerializePublish(PublishContentRequest request)
        => JsonSerializer.Serialize(request, ContentPublicationJsonContext.Default.PublishContentRequest);

    private static StringContent JsonContent(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        var payload = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize(payload, typeInfo);
    }

    private static void AssertNoSensitiveLeak(string payload)
    {
        payload.Should().NotContain("Npgsql");
        payload.Should().NotContain("System.");
        payload.Should().NotContain("ConnectionString");
        payload.Should().NotContain("content_publication_routes");
        payload.Should().NotContain(" at Honua.");
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using System.Security.Claims;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class FolderEndpointsTests : IAsyncLifetime
{
    private readonly FacetAuthorization _authorization = new();
    private readonly ILogger _mutationLog = Substitute.For<ILogger>();
    private readonly WebAppFixture _fixture;

    public FolderEndpointsTests()
    {
        _mutationLog.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        _fixture = new WebAppFixture();
        _fixture.ConfigureWebHost(b =>
            {
                b.UseEnvironment("Test");
                b.UseSetting("HONUA_DEV_AUTH", "false");
                b.UseSetting("HONUA_ADMIN_PASSWORD", "folder-test-key");
                b.ConfigureLogging(logging =>
                {
                    var provider = Substitute.For<ILoggerProvider>();
                    provider.CreateLogger(Arg.Any<string>()).Returns(NullLogger.Instance);
                    provider.CreateLogger("FolderMutations").Returns(_mutationLog);
                    logging.AddProvider(provider);
                });
            })
            .ConfigureServices(services =>
            {
                FolderPostgresTestHost.Configure(services, () => _fixture.CurrentSchema);
                services.AddSingleton<IOperatorAuthorizationEvaluator>(_authorization);
            });
    }

    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await FolderPostgresTestHost.InstallSchemaAsync(_fixture);
        _client = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", "folder-test-key"));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/folders")]
    [Endpoint("POST /api/v1/admin/folders")]
    [Endpoint("PATCH /api/v1/admin/folders/{id}")]
    [Endpoint("DELETE /api/v1/admin/folders/{id}")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/folder")]
    public async Task FolderLifecycle_WithCurrentEtag_MovesAllFacetsAndPreservesAliases()
    {
        var listing = await _client.GetAsync("/api/v1/admin/folders");
        listing.StatusCode.Should().Be(HttpStatusCode.OK);
        var stale = listing.Headers.ETag!.ToString();
        _client.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", stale);
        var created = await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "Survey" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var payload = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = payload.RootElement.GetProperty("data").GetProperty("metadata").GetProperty("id").GetString();
        var staleMove = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = id });
        staleMove.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        SetEtag(created);
        var moved = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = id });
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await AssertMembership(id);
        var filtered = await _client.GetStringAsync($"/api/v1/admin/services?folderId={id}");
        filtered.Should().Contain("test").And.Contain("Survey");
        SetEtag(moved);
        var nonempty = await _client.DeleteAsync($"/api/v1/admin/folders/{id}");
        nonempty.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var renamed = await _client.PatchAsJsonAsync($"/api/v1/admin/folders/{id}", new { name = "Survey2", title = "Field survey" });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        using var renamedBody = JsonDocument.Parse(await renamed.Content.ReadAsStringAsync());
        renamedBody.RootElement.GetProperty("data").GetProperty("previousNames")[0].GetString().Should().Be("Survey");
        SetEtag(renamed);
        var root = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = (string?)null });
        root.StatusCode.Should().Be(HttpStatusCode.NoContent);
        await AssertMembership(null);
        SetEtag(root);
        (await _client.DeleteAsync($"/api/v1/admin/folders/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertAuditOperationIdentity();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/folders")]
    [Endpoint("DELETE /api/v1/admin/folders/{id}")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/folder")]
    public async Task FolderRefusals_NameTheCause()
    {
        SetEtag(await _client.GetAsync("/api/v1/admin/folders"));
        var created = await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "Survey" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = createdBody.RootElement.GetProperty("data").GetProperty("metadata").GetProperty("id").GetString();
        SetEtag(created);

        var duplicate = await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "survey" });
        (await ProblemDetailAsync(duplicate, HttpStatusCode.Conflict))
            .Should().ContainEquivalentOf("Folder name 'survey' is in use or reserved by another folder.");

        var unknownFolder = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = "no-such-folder" });
        (await ProblemDetailAsync(unknownFolder, HttpStatusCode.NotFound)).Should().Be("Folder 'no-such-folder' was not found.");

        var unknownService = await _client.PutAsJsonAsync("/api/v1/admin/services/no-such-service/folder", new { folderId = id });
        (await ProblemDetailAsync(unknownService, HttpStatusCode.NotFound)).Should().Be("Service 'no-such-service' was not found.");

        var moved = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = id });
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent);
        SetEtag(moved);
        var nonempty = await _client.DeleteAsync($"/api/v1/admin/folders/{id}");
        (await ProblemDetailAsync(nonempty, HttpStatusCode.Conflict))
            .Should().Be("Folder 'Survey' still holds services: test. Move them out of the folder, then delete it.");
    }

    private static async Task<string?> ProblemDetailAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, text);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        return JsonElement.Parse(text).GetProperty("detail").GetString();
    }

    private void AssertAuditOperationIdentity()
    {
        var operationIds = _mutationLog.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[2])
            .OfType<IEnumerable<KeyValuePair<string, object?>>>()
            .Select(state => state.Single(item => item.Key == "OperationId").Value);
        operationIds.Should().Equal("folder.create", "service.move", "folder.update", "service.move", "folder.delete");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/folder")]
    [Endpoint("POST /api/v1/operations/handles/{handleId}/compensate")]
    public async Task ServiceMove_Compensate_RestoresThePriorFolder_AndRefusesAfterACatalogChange()
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
        var before = await store.GetCurrentAsync();
        var priorFolder = before.Graph.Services.Where(service => service.Metadata.Name == "test").Select(service => service.FolderId)
            .Distinct().Single();
        SetEtag(await _client.GetAsync("/api/v1/admin/folders"));
        var created = await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "RestoreTarget" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var folderId = createdBody.RootElement.GetProperty("data").GetProperty("metadata").GetProperty("id").GetString();
        SetEtag(created);
        var moved = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId });
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var instanceId = moved.Headers.GetValues("X-Honua-Operation-Instance-Id").Single();
        var restored = await _client.PostAsync($"/api/v1/operations/handles/{instanceId}/compensate", null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK, await restored.Content.ReadAsStringAsync());
        await AssertMembership(priorFolder);
        var repeat = await _client.PostAsync($"/api/v1/operations/handles/{instanceId}/compensate", null);
        repeat.StatusCode.Should().Be(HttpStatusCode.OK);

        SetEtag(await _client.GetAsync("/api/v1/admin/folders"));
        var movedAgain = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId });
        movedAgain.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var changedInstance = movedAgain.Headers.GetValues("X-Honua-Operation-Instance-Id").Single();
        SetEtag(movedAgain);
        (await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "UnrelatedCatalogChange" })).StatusCode.Should().Be(HttpStatusCode.Created);
        var refused = await _client.PostAsync($"/api/v1/operations/handles/{changedInstance}/compensate", null);
        ((int)refused.StatusCode).Should().Be(412);
        SetEtag(await _client.GetAsync("/api/v1/admin/folders"));
        (await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = priorFolder })).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/folders")]
    public async Task CreateFolder_WithoutPrecondition_Returns428()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "Survey" });
        ((int)response.StatusCode).Should().Be(428);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/folders")]
    [Endpoint("PATCH /api/v1/admin/folders/{id}")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/folder")]
    public async Task FolderEdits_AfterUnrelatedCatalogWrite_AcceptTheListedEtag()
    {
        var listing = await _client.GetAsync("/api/v1/admin/folders");
        _client.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", listing.Headers.ETag!.ToString());
        var created = await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "Survey" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync())
            .GetProperty("data").GetProperty("metadata").GetProperty("id").GetString();
        var listedEtag = (await _client.GetAsync("/api/v1/admin/folders")).Headers.ETag!.ToString();
        await SaveUnrelatedServiceSettingAsync();
        _client.DefaultRequestHeaders.Remove("If-Match");
        _client.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", listedEtag);

        var renamed = await _client.PatchAsJsonAsync($"/api/v1/admin/folders/{id}", new { name = "Survey2" });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK, await renamed.Content.ReadAsStringAsync());
        SetEtag(renamed);
        await SaveUnrelatedServiceSettingAsync();
        var moved = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = id });
        moved.StatusCode.Should().Be(HttpStatusCode.NoContent, await moved.Content.ReadAsStringAsync());
    }

    private async Task SaveUnrelatedServiceSettingAsync()
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
        var current = await store.GetCurrentAsync();
        await store.SaveAsync(current.Graph with
        {
            Services = current.Graph.Services
                .Select(service => service with { Metadata = service.Metadata with { Title = Guid.NewGuid().ToString("N") } })
                .ToArray(),
            Revision = current.Graph.Revision + 1
        }, current.Etag);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/folder")]
    public async Task MoveService_WhenLogicalServiceDenied_DoesNotSaveEvenForCurrentMembership()
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
        var original = await store.GetCurrentAsync();
        var facets = original.Graph.Services.Where(s => s.Metadata.Name == "test").ToArray();
        facets.Length.Should().BeGreaterThan(1);
        _authorization.DeniedService = facets[^1].Metadata.Name;
        _client.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", FolderCatalogPrecondition.Compute(original.Graph));
        var response = await _client.PutAsJsonAsync("/api/v1/admin/services/test/folder", new { folderId = (string?)null });
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await store.GetCurrentAsync()).Etag.Should().Be(original.Etag);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/folders")]
    public async Task CreateFolder_WithConcurrentSnapshotEtag_OnlyOneWriteCommits()
    {
        var listing = await _client.GetAsync("/api/v1/admin/folders");
        SetEtag(listing);
        var responses = await Task.WhenAll(
            _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "SurveyA" }),
            _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "SurveyB" }));
        responses.Select(r => r.StatusCode).Should().BeEquivalentTo(
            new[] { HttpStatusCode.Created, HttpStatusCode.PreconditionFailed });
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/folders")]
    [Endpoint("POST /api/v1/admin/folders")]
    public async Task FolderScope_OmittedOrSuppliedNamespace_UsesPublicationOwnership()
    {
        SetEtag(await _client.GetAsync("/api/v1/admin/folders"));
        var unscoped = await _client.PostAsJsonAsync("/api/v1/admin/folders", new { name = "Shared" });
        unscoped.StatusCode.Should().Be(HttpStatusCode.Created);
        using var unscopedBody = JsonDocument.Parse(await unscoped.Content.ReadAsStringAsync());
        unscopedBody.RootElement.GetProperty("data").GetProperty("metadata").GetProperty("tenant")
            .ValueKind.Should().Be(JsonValueKind.Null);
        SetEtag(unscoped);
        var scoped = await _client.PostAsJsonAsync("/api/v1/admin/folders?namespace=workspace", new { name = "Owned" });
        scoped.StatusCode.Should().Be(HttpStatusCode.Created);
        using var scopedBody = JsonDocument.Parse(await scoped.Content.ReadAsStringAsync());
        scopedBody.RootElement.GetProperty("data").GetProperty("metadata").GetProperty("tenant")
            .GetString().Should().Be("public");
        var listing = await _client.GetStringAsync("/api/v1/admin/folders");
        listing.Should().Contain("Shared").And.NotContain("Owned");
        var scopedListing = await _client.GetStringAsync("/api/v1/admin/folders?namespace=workspace");
        scopedListing.Should().Contain("Owned").And.NotContain("Shared");
    }

    private sealed class FacetAuthorization : IOperatorAuthorizationEvaluator
    {
        public string? DeniedService { get; set; }

        public Task<AccessDecision> EvaluateAsync(ClaimsPrincipal principal, OperatorAuthorizationRequest request,
            CancellationToken cancellationToken = default)
            => Task.FromResult(request.ResourceType == OperatorResourceType.PublishedService && request.ResourceId == DeniedService
                ? AccessDecision.Forbidden("Facet is not authorized.") : AccessDecision.Allowed());
    }

    private async Task AssertMembership(string? folderId)
    {
        using var scope = _fixture.Services.CreateScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>().GetCurrentAsync();
        var facets = snapshot.Graph.Services.Where(service => service.Metadata.Name == "test").ToArray();
        facets.Length.Should().BeGreaterThan(1);
        facets.Should().OnlyContain(service => service.FolderId == folderId);
    }

    private void SetEtag(HttpResponseMessage response)
    {
        _client.DefaultRequestHeaders.Remove("If-Match");
        _client.DefaultRequestHeaders.TryAddWithoutValidation("If-Match", response.Headers.ETag!.ToString());
    }
}

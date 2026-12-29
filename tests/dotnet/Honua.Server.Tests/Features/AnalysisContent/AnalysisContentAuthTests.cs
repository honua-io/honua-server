// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.AnalysisContent;

public sealed class AnalysisContentAuthFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().ConfigureWebHost(builder =>
    {
        builder.UseSetting("HONUA_DEV_AUTH", "false");
        builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
        builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
    });

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class AnalysisContentAuthTests(AnalysisContentAuthFixture fixture)
    : IClassFixture<AnalysisContentAuthFixture>
{
    private static readonly (HttpMethod Method, string Path)[] AllGroupRoutes =
    [
        (HttpMethod.Get, "/api/v1/analysis/content/definitions"),
        (HttpMethod.Post, "/api/v1/analysis/content/definitions"),
        (HttpMethod.Get, "/api/v1/analysis/content/definitions/def-1"),
        (HttpMethod.Post, "/api/v1/analysis/content/definitions/def-1/versions/1/runs"),
        (HttpMethod.Get, "/api/v1/analysis/artifacts/art-1"),
        (HttpMethod.Get, "/api/v1/analysis/jobs/job-1/logs"),
        (HttpMethod.Get, "/api/v1/analysis/jobs/job-1/failure"),
    ];

    private static readonly string[] PostRoutes =
    [
        "/api/v1/analysis/content/definitions",
        "/api/v1/analysis/content/definitions/def-1/versions",
        "/api/v1/analysis/content/definitions/def-1/versions/1/estimate",
        "/api/v1/analysis/content/definitions/def-1/versions/1/preview",
        "/api/v1/analysis/content/definitions/def-1/versions/1/runs",
        "/api/v1/analysis/content/definitions/def-1/versions/1/reruns",
    ];

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/analysis/content/definitions")]
    [Endpoint("POST /api/v1/analysis/content/definitions")]
    [Endpoint("GET /api/v1/analysis/content/definitions/{definitionId}")]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/runs")]
    [Endpoint("GET /api/v1/analysis/artifacts/{artifactId}")]
    [Endpoint("GET /api/v1/analysis/jobs/{jobId}/logs")]
    [Endpoint("GET /api/v1/analysis/jobs/{jobId}/failure")]
    public async Task AnalysisContentEndpoints_AnonymousCaller_Returns401()
    {
        using var client = fixture.App.CreateClient();
        client.DefaultRequestHeaders.Clear();

        foreach (var (method, path) in AllGroupRoutes)
        {
            using var response = await SendAsync(client, method, path);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"{method} {path}");
        }
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/analysis/content/definitions")]
    [Endpoint("POST /api/v1/analysis/content/definitions")]
    [Endpoint("GET /api/v1/analysis/content/definitions/{definitionId}")]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/runs")]
    [Endpoint("GET /api/v1/analysis/artifacts/{artifactId}")]
    [Endpoint("GET /api/v1/analysis/jobs/{jobId}/logs")]
    [Endpoint("GET /api/v1/analysis/jobs/{jobId}/failure")]
    public async Task AnalysisContentEndpoints_OpsReadApiKey_Returns403()
    {
        using var client = await CreateApiKeyClientAsync("analysis-content-ops-read", [AdminApiKeyPermission.OpsRead]);

        foreach (var (method, path) in AllGroupRoutes)
        {
            using var response = await SendAsync(client, method, path);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{method} {path}");
        }
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/analysis/content/definitions")]
    [Endpoint("POST /api/v1/analysis/content/definitions")]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions")]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/estimate")]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/preview")]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/runs")]
    [Endpoint("POST /api/v1/analysis/content/definitions/{definitionId}/versions/{contentVersion}/reruns")]
    public async Task AnalysisContentPostEndpoints_ReadOnlyApiKey_Returns403WhileSafeGetIsAllowed()
    {
        using var client = await CreateApiKeyClientAsync("analysis-content-readonly", ["admin:read"]);

        using var getResponse = await client.GetAsync("/api/v1/analysis/content/definitions");
        getResponse.StatusCode.Should().Be(HttpStatusCode.OK, "admin:read permits safe GET methods");

        foreach (var path in PostRoutes)
        {
            using var response = await SendAsync(client, HttpMethod.Post, path);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"POST {path}");
        }
    }

    private async Task<HttpClient> CreateApiKeyClientAsync(string name, IReadOnlyList<string> permissions)
    {
        var store = fixture.App.Services.GetRequiredService<IAdminApiKeyStore>();
        var key = await store.CreateAsync(
            name,
            permissions,
            DateTimeOffset.UtcNow.AddMinutes(5),
            "test",
            CancellationToken.None);

        var client = fixture.App.CreateClient();
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-API-Key", key.Key);
        return client;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post)
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request);
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("GET /api/v1/analysis/artifacts/{artifactId}")]
    [Endpoint("GET /api/v1/analysis/content/definitions/{definitionId}")]
    [Endpoint("POST /api/v1/analysis/content/definitions")]
    public async Task AnalysisContentArtifactAndPackage_ReadOnlyKey_RedactsInlineDataAndRefusesSaveBack()
    {
        var store = fixture.App.Services.GetRequiredService<Honua.Core.Features.AnalysisContent.Abstractions.IAnalysisContentStore>();
        await SeedPublicAnalysisItemAsync(store);
        var artifact = CreateInlineDataArtifact("art-readonly-test");
        await store.UpsertArtifactAsync(artifact, CancellationToken.None);
        using var readOnly = await CreateApiKeyClientAsync("analysis-redact-ro", ["admin:read"]);
        using var admin = fixture.App.CreateAdminClient();

        using var roRes = await readOnly.GetAsync($"/api/v1/analysis/artifacts/{artifact.ArtifactId}");
        using var adminRes = await admin.GetAsync($"/api/v1/analysis/artifacts/{artifact.ArtifactId}");
        roRes.StatusCode.Should().Be(HttpStatusCode.OK);
        adminRes.StatusCode.Should().Be(HttpStatusCode.OK);
        (await roRes.Content.ReadAsStringAsync()).Should().NotContain("secret-row");
        (await adminRes.Content.ReadAsStringAsync()).Should().Contain("secret-row");

        var badSave = """{"kind":"AnalysisPackage","name":"pkg","analysisPackage":{"plan":{"planId":"p","intentId":"i","steps":[{"stepId":"s","kind":"Source","inputs":{"data":"redacted:data-uri:bytes=10:sha256=abc"}}],"outputs":[]}}}""";
        using var saveRes = await admin.PostAsync("/api/v1/analysis/content/definitions", new StringContent(badSave, Encoding.UTF8, "application/json"));
        saveRes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static Task<Honua.Core.Features.AnalysisContent.Domain.AnalysisContentItem> SeedPublicAnalysisItemAsync(
        Honua.Core.Features.AnalysisContent.Abstractions.IAnalysisContentStore store)
        => store.CreateItemAsync(
            new Honua.Core.Features.AnalysisContent.Domain.AnalysisContentItem
            {
                ItemId = "item-1",
                Kind = Honua.Core.Features.AnalysisContent.Domain.AnalysisContentKind.SavedQuery,
                Name = "item-1",
                Title = "item-1",
                CurrentVersion = 1,
                CurrentVersionId = "ver-1",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                TenantId = "public",
            },
            new Honua.Core.Features.AnalysisContent.Domain.AnalysisContentVersion
            {
                VersionId = "ver-1",
                ItemId = "item-1",
                Version = 1,
                Kind = Honua.Core.Features.AnalysisContent.Domain.AnalysisContentKind.SavedQuery,
                SavedQuery = new Honua.Core.Features.AnalysisContent.Domain.SavedQueryContent { LayerId = 1 },
                ContentHash = "item-1-hash",
                CreatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

    private static Honua.Core.Features.AnalysisContent.Domain.ResultArtifactRecord CreateInlineDataArtifact(string artifactId) => new()
    {
        ArtifactId = artifactId,
        ResultPackageId = "pkg-1",
        JobId = "job-missing",
        SourceItemId = "item-1",
        SourceVersion = 1,
        SourceVersionId = "ver-1",
        Kind = Honua.Core.Features.Geoprocessing.Domain.ArtifactKind.FeatureLayer,
        Label = "out",
        Uri = "data:application/geo+json,{\"secret\":\"secret-row\"}",
        CreatedAt = DateTimeOffset.UtcNow,
    };
}

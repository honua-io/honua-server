// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class GeoServicesMigrationEvidenceEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().UsePrivateDatabase();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest")]
    public async Task RecordManifest_WithValidArtifact_PersistsListAndManifest()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices-rest/migrations/run-write/manifest",
            new
            {
                sourceUrl = "https://example.com/arcgis/rest/services/Write/FeatureServer",
                sourceDisplayName = "Write Source",
                sourceVersion = "11.2",
                createdAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                actor = "honua-migrate",
                manifest = BuildManifest(targetCount: 2)
            });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var recordPayload = await response.Content.ReadFromJsonAsync<JsonDocument>())
        {
            recordPayload!.RootElement.GetProperty("runId").GetString().Should().Be("run-write");
            recordPayload.RootElement.GetProperty("sourceDisplayName").GetString().Should().Be("Write Source");
        }

        var listResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?sourceUrl=Write");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var listPayload = await listResponse.Content.ReadFromJsonAsync<JsonDocument>())
        {
            var item = listPayload!.RootElement.GetProperty("items")[0];
            item.GetProperty("runId").GetString().Should().Be("run-write");
            item.GetProperty("targetResourceCount").GetInt32().Should().Be(2);
        }

        var manifestResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/run-write/manifest");
        manifestResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var manifestPayload = await manifestResponse.Content.ReadFromJsonAsync<JsonDocument>();
        manifestPayload!.RootElement.GetProperty("targetResources").GetArrayLength().Should().Be(2);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest")]
    public async Task RecordManifest_WithNonUtcCreatedAtOffset_PersistsUtcInstant()
    {
        var nonUtc = DateTimeOffset.Parse("2026-12-28T10:00:00-05:00", System.Globalization.CultureInfo.InvariantCulture);
        var expectedUtc = nonUtc.ToUniversalTime();

        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices-rest/migrations/run-offset/manifest",
            new
            {
                sourceUrl = "https://example.com/geoservices/rest/services/Offset/FeatureServer",
                sourceDisplayName = "Offset Source",
                sourceVersion = "11.2",
                createdAt = "2026-12-28T10:00:00-05:00",
                actor = "honua-migrate",
                manifest = BuildManifest(targetCount: 1)
            });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var recordPayload = await response.Content.ReadFromJsonAsync<JsonDocument>())
        {
            var recorded = recordPayload!.RootElement.GetProperty("createdAt").GetDateTimeOffset();
            recorded.Offset.Should().Be(TimeSpan.Zero);
            recorded.Should().Be(expectedUtc);
        }

        var listResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?sourceUrl=Offset");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var listPayload = await listResponse.Content.ReadFromJsonAsync<JsonDocument>();
        var item = listPayload!.RootElement.GetProperty("items")[0];
        var stored = item.GetProperty("createdAt").GetDateTimeOffset();
        stored.Offset.Should().Be(TimeSpan.Zero);
        stored.Should().Be(expectedUtc);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest")]
    public async Task StoreSaveManifest_WithNonUtcCreatedAtOffset_PersistsUtcInstant()
    {
        var nonUtc = DateTimeOffset.Parse("2026-12-28T10:00:00-05:00", System.Globalization.CultureInfo.InvariantCulture);
        await SeedRun("run-store-offset", "https://example.com/geoservices/StoreOffset", nonUtc);

        var listResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?sourceUrl=StoreOffset");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var listPayload = await listResponse.Content.ReadFromJsonAsync<JsonDocument>();
        var stored = listPayload!.RootElement.GetProperty("items")[0].GetProperty("createdAt").GetDateTimeOffset();
        stored.Offset.Should().Be(TimeSpan.Zero);
        stored.Should().Be(nonUtc.ToUniversalTime());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest")]
    public async Task RecordManifest_TwiceAfterParity_UpsertsManifestAndClearsParity()
    {
        await PostManifestAsync("run-upsert", BuildManifestRequest("Initial", "11.1", 1));
        var parityResponse = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices-rest/migrations/run-upsert/parity",
            new { parity = BuildParity(GeoServicesMigrationParityClassifications.Pass) });
        parityResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await PostManifestAsync("run-upsert", BuildManifestRequest("Updated", "11.2", 3));

        var listResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var listPayload = await listResponse.Content.ReadFromJsonAsync<JsonDocument>())
        {
            listPayload!.RootElement.GetProperty("totalCount").GetInt32().Should().Be(1);
            var item = listPayload.RootElement.GetProperty("items")[0];
            item.GetProperty("runId").GetString().Should().Be("run-upsert");
            item.GetProperty("sourceUrl").GetString().Should().Be("https://example.com/geoservices/Updated");
            item.GetProperty("sourceDisplayName").GetString().Should().Be("Updated Source");
            item.GetProperty("sourceVersion").GetString().Should().Be("11.2");
            item.GetProperty("actor").GetString().Should().Be("updated-actor");
            item.GetProperty("targetResourceCount").GetInt32().Should().Be(3);
            item.GetProperty("status").GetString().Should().Be("manifest-only");
            item.GetProperty("hasParity").GetBoolean().Should().BeFalse();
        }

        var manifestResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/run-upsert/manifest");
        manifestResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var manifestPayload = await manifestResponse.Content.ReadFromJsonAsync<JsonDocument>())
        {
            manifestPayload!.RootElement.GetProperty("targetResources").GetArrayLength().Should().Be(3);
        }

        var getParityResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/run-upsert/parity");
        getParityResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices-rest/migrations/{runId}/parity")]
    public async Task RecordParity_WithoutManifest_ReturnsConflict()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices-rest/migrations/missing-manifest/parity",
            new { parity = BuildParity(GeoServicesMigrationParityClassifications.Pass) });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("manifest");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices-rest/migrations/{runId}/parity")]
    public async Task RecordParity_AfterManifest_PersistsParityAndPromotesListStatus()
    {
        await SeedRun("run-parity-write", "https://example.com/arcgis/Parity");

        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices-rest/migrations/run-parity-write/parity",
            new { parity = BuildParity(GeoServicesMigrationParityClassifications.Fail) });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var parityPayload = await response.Content.ReadFromJsonAsync<JsonDocument>())
        {
            parityPayload!.RootElement.GetProperty("classification").GetString().Should().Be("fail");
        }

        var listResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?status=fail");
        listResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var listPayload = await listResponse.Content.ReadFromJsonAsync<JsonDocument>())
        {
            var item = listPayload!.RootElement.GetProperty("items")[0];
            item.GetProperty("runId").GetString().Should().Be("run-parity-write");
            item.GetProperty("hasParity").GetBoolean().Should().BeTrue();
        }

        var parityResponse = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/run-parity-write/parity");
        parityResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var fetchedParity = await parityResponse.Content.ReadFromJsonAsync<JsonDocument>();
        fetchedParity!.RootElement.GetProperty("classification").GetString().Should().Be("fail");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices-rest/migrations/{runId}/parity")]
    public async Task RecordParity_ClassificationInAnotherCase_StoresTheDocumentedValue()
    {
        await SeedRun("run-parity-case", "https://example.com/server/ParityCase");

        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices-rest/migrations/run-parity-case/parity",
            new { parity = BuildParity("Fail") });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetParityAsync("run-parity-case"))!.Classification.Should().Be(GeoServicesMigrationParityClassifications.Fail);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations")]
    public async Task ListMigrations_EmptyStore_ReturnsEmptyPage()
    {
        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        payload.Should().NotBeNull();

        var root = payload!.RootElement;
        root.GetProperty("totalCount").GetInt32().Should().Be(0);
        root.GetProperty("items").GetArrayLength().Should().Be(0);
        root.GetProperty("page").GetInt32().Should().Be(0);
        root.GetProperty("pageSize").GetInt32().Should().Be(25);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations")]
    public async Task ListMigrations_AfterSeeding_ReturnsSummariesNewestFirst()
    {
        await SeedRun("run-a", "https://example.com/arcgis/Parcels", DateTimeOffset.UtcNow.AddMinutes(-10));
        await SeedRun("run-b", "https://example.com/arcgis/Roads", DateTimeOffset.UtcNow);

        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var items = payload!.RootElement.GetProperty("items");

        items.GetArrayLength().Should().Be(2);
        items[0].GetProperty("runId").GetString().Should().Be("run-b");
        items[0].GetProperty("status").GetString().Should().Be("manifest-only");
        items[0].GetProperty("hasParity").GetBoolean().Should().BeFalse();
        items[1].GetProperty("runId").GetString().Should().Be("run-a");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations")]
    public async Task ListMigrations_FilterBySourceUrl_FiltersCaseInsensitive()
    {
        await SeedRun("run-a", "https://example.com/arcgis/Parcels");
        await SeedRun("run-b", "https://example.com/arcgis/Roads");

        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?sourceUrl=parcels");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        payload!.RootElement.GetProperty("totalCount").GetInt32().Should().Be(1);
        payload.RootElement.GetProperty("items")[0].GetProperty("runId").GetString().Should().Be("run-a");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations")]
    public async Task ListMigrations_FilterByStatus_PromotesParityClassification()
    {
        await SeedRun("run-a", "https://example.com/a");
        await SeedRun("run-b", "https://example.com/b");
        await SaveParityAsync("run-b", BuildParity(GeoServicesMigrationParityClassifications.Warn));

        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?status=warn");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        payload!.RootElement.GetProperty("totalCount").GetInt32().Should().Be(1);
        var item = payload.RootElement.GetProperty("items")[0];
        item.GetProperty("runId").GetString().Should().Be("run-b");
        item.GetProperty("status").GetString().Should().Be("warn");
        item.GetProperty("hasParity").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations")]
    public async Task ListMigrations_UnknownStatus_ReturnsBadRequest()
    {
        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?status=bogus");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("status");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations")]
    public async Task ListMigrations_InvalidPagination_ReturnsBadRequest()
    {
        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations?page=-1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations")]
    public async Task ListMigrations_WithPagination_ReturnsRequestedSliceAndTotalCount()
    {
        var now = DateTimeOffset.UtcNow;
        await SeedRun("run-oldest", "https://example.com/geoservices/Oldest", now.AddMinutes(-30));
        await SeedRun("run-middle", "https://example.com/geoservices/Middle", now.AddMinutes(-20));
        await SeedRun("run-newest", "https://example.com/geoservices/Newest", now.AddMinutes(-10));

        await AssertPageAsync(page: 1, pageSize: 1, expectedRunId: "run-middle");
        await AssertPageAsync(page: 1, pageSize: 2, expectedRunId: "run-oldest");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest")]
    public async Task GetManifest_KnownRun_ReturnsManifestArtifact()
    {
        await SeedRun("run-a", "https://example.com/arcgis/Roads", targetCount: 3);

        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/run-a/manifest");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var root = payload!.RootElement;
        root.GetProperty("artifactKind").GetString().Should().Be("honua.migration.manifest");
        root.GetProperty("sourceKind").GetString().Should().Be("geoservices-rest");
        root.GetProperty("targetResources").GetArrayLength().Should().Be(3);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest")]
    public async Task GetManifest_UnknownRun_Returns404()
    {
        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/missing/manifest");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations/{runId}/parity")]
    public async Task GetParity_KnownRun_ReturnsParityArtifact()
    {
        await SeedRun("run-a", "https://example.com/arcgis/Roads");
        await SaveParityAsync("run-a", BuildParity(GeoServicesMigrationParityClassifications.Pass));

        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/run-a/parity");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var root = payload!.RootElement;
        root.GetProperty("artifactKind").GetString().Should().Be("honua.migration.arcgis-parity");
        root.GetProperty("classification").GetString().Should().Be("pass");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations/{runId}/parity")]
    public async Task GetParity_RunHasNoParity_Returns404()
    {
        await SeedRun("run-a", "https://example.com/arcgis/Roads");

        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/run-a/parity");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().Contain("parity");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/geoservices-rest/migrations/{runId}/parity")]
    public async Task GetParity_UnknownRun_Returns404()
    {
        var response = await _client.GetAsync("/api/v1/admin/import/geoservices-rest/migrations/missing/parity");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static ManifestRequest BuildManifestRequest(string label, string version, int targetCount)
        => new()
        {
            SourceUrl = $"https://example.com/geoservices/{label}",
            SourceDisplayName = $"{label} Source",
            SourceVersion = version,
            Actor = $"{label.ToLowerInvariant()}-actor",
            TargetCount = targetCount
        };

    private sealed record ManifestRequest
    {
        public required string SourceUrl { get; init; }
        public required string SourceDisplayName { get; init; }
        public required string SourceVersion { get; init; }
        public required string Actor { get; init; }
        public required int TargetCount { get; init; }
    }

    private async Task PostManifestAsync(string runId, ManifestRequest request)
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/admin/import/geoservices-rest/migrations/{runId}/manifest",
            new
            {
                sourceUrl = request.SourceUrl,
                sourceDisplayName = request.SourceDisplayName,
                sourceVersion = request.SourceVersion,
                createdAt = DateTimeOffset.UtcNow,
                actor = request.Actor,
                manifest = BuildManifest(request.TargetCount)
            });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task AssertPageAsync(int page, int pageSize, string expectedRunId)
    {
        var response = await _client.GetAsync($"/api/v1/admin/import/geoservices-rest/migrations?page={page}&pageSize={pageSize}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var payload = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var root = payload!.RootElement;
        root.GetProperty("totalCount").GetInt32().Should().Be(3);
        root.GetProperty("page").GetInt32().Should().Be(page);
        root.GetProperty("pageSize").GetInt32().Should().Be(pageSize);
        var items = root.GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("runId").GetString().Should().Be(expectedRunId);
    }

    private async Task SeedRun(
        string runId,
        string sourceUrl,
        DateTimeOffset? createdAt = null,
        int targetCount = 1)
    {
        var record = new GeoServicesMigrationRunRecord
        {
            RunId = runId,
            SourceUrl = sourceUrl,
            SourceDisplayName = "ArcGIS Source",
            SourceVersion = "11.2",
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            Actor = "operator@example.com"
        };

        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGeoServicesMigrationEvidenceStore>();
        await store.SaveManifestAsync(record, BuildManifest(targetCount));
    }

    private async Task SaveParityAsync(string runId, GeoServicesMigrationParityArtifact parity)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGeoServicesMigrationEvidenceStore>();
        await store.SaveParityAsync(runId, parity);
    }

    private async Task<GeoServicesMigrationParityArtifact?> GetParityAsync(string runId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGeoServicesMigrationEvidenceStore>();
        return await store.GetParityAsync(runId);
    }

    private static MigrationManifestArtifact BuildManifest(int targetCount = 1)
    {
        var compatibility = new MigrationCompatibilityAssessment
        {
            Level = "compatible",
            Reason = "Layer can be represented.",
            ManualSteps = []
        };

        var targets = Enumerable.Range(0, targetCount)
            .Select(i => new MigrationManifestTargetResource
            {
                SourceResourceId = $"resource:Roads:layer:{i}",
                SourceKind = "layer",
                Action = "publish",
                TargetResourceId = $"target:resource:roads:layer-{i}",
                TargetServiceName = "roads",
                TargetResourceName = $"layer-{i}",
                Compatibility = compatibility
            })
            .ToArray();

        return new MigrationManifestArtifact
        {
            SourceKind = "geoservices-rest",
            Source = new MigrationSourceIdentity
            {
                DisplayName = "ArcGIS Source",
                BaseUrl = "https://example.com/arcgis/rest/services/Roads/FeatureServer",
                Product = "ArcGIS",
                Version = "11.2"
            },
            Summary = new MigrationManifestSummary
            {
                SourceResourceCount = targetCount,
                TargetResourceCount = targetCount
            },
            TargetResources = targets
        };
    }

    private static GeoServicesMigrationParityArtifact BuildParity(string classification)
    {
        return new GeoServicesMigrationParityArtifact
        {
            SourceKind = "geoservices-rest",
            Source = new MigrationSourceIdentity
            {
                DisplayName = "ArcGIS Source",
                BaseUrl = "https://example.com/arcgis/rest/services/Roads/FeatureServer"
            },
            Classification = classification,
            Reasons = []
        };
    }
}

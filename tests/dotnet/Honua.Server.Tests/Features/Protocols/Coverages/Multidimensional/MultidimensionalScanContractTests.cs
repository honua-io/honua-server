// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Formats;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.Coverages.Multidimensional;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiCoverages)]
[Operation(Operations.Query)]
public sealed partial class MultidimensionalScanContractTests : IAsyncLifetime
{
    private const string AdminRoute = "/api/v1/admin/multidim-coverages";
    private const string PinnedNetCdfSha256 = "35d78825346315fefec903073428df9096738fb1f06396b755e5423d75b8ddd0";
    private const string FixtureBucket = "honua-multidim-fixtures";
    private const string FixtureKey = "fixtures/sea-surface-temperature-groups.nc";
    private const string DerivedZarrRoot = "fixtures/sea-surface-temperature-groups.zarr";

    private readonly Dictionary<string, byte[]> _zarrObjects = new(StringComparer.Ordinal);
    private readonly InMemoryExecutionJobStore _jobStore = new();
    private readonly InMemoryJobQueue _jobQueue = new();
    private readonly StubJobWorkerPresence _workers = new(RuntimeProfiles.Native);
    private readonly WebAppFixture _fixture;
    private HttpClient _adminClient = null!;
    private HttpClient _publicClient = null!;

    public MultidimensionalScanContractTests()
    {
        LoadRealDerivedZarrObjects(_zarrObjects);
        var rangeReader = new InMemoryZarrRangeReader(_zarrObjects);
        _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IExecutionJobStore>();
                services.RemoveAll<IJobQueue>();
                services.RemoveAll<IJobWorkerPresence>();
                services.RemoveAll<ICloudRangeReader>();
                services.AddSingleton<IExecutionJobStore>(_jobStore);
                services.AddSingleton<IJobQueue>(_jobQueue);
                services.AddSingleton<IJobWorkerPresence>(_workers);
                services.AddSingleton<ICloudRangeReader>(rangeReader);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _adminClient = _fixture.Client;
        _publicClient = _fixture.CreateClient();
        _publicClient.DefaultRequestHeaders.Clear();
    }

    public async Task DisposeAsync()
    {
        _publicClient.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}/coverage")]
    [Endpoint("GET /api/v1/datacubes/{layerId}/plan")]
    public async Task PinnedNetCdf_ScanAndFollowReturnedLinks_ReadsExactVariableAreaTimeSubset()
    {
        AssertPinnedNetCdfSha256();
        var (id, jobResult) = await RegisterAndCompleteScanAsync("pinned-sst", FixtureKey, LoadPinnedEnvelopeJson());
        try
        {
            var scanUrl = jobResult.RootElement.GetProperty("coverage").GetProperty("scanDocumentUrl").GetString()!;
            using var scanDoc = await FetchPublicScanDocumentAsync(scanUrl);
            AssertScanDocumentFieldsAndNoStorageLeaks(scanDoc);

            var links = scanDoc.RootElement.GetProperty("derivedLinks");
            var ogcUrl = links.GetProperty("ogcCoveragesUrl").GetString()!;
            var planUrl = links.GetProperty("zarrPlanUrl").GetString()!;
            var storeId = links.GetProperty("zarrStoreId").GetInt64();
            links.GetProperty("zarrVersion").GetString().Should().StartWith("v1:");

            await AssertCoverageJsonSubsetAsync(ogcUrl, "2024-01-02T00:00:00Z", [30, 29, 26, 25]);
            await AssertCoverageJsonSubsetAsync(ogcUrl, "2024-01-01T00:00:00Z", [15, 16, 19, 20]);
            await AssertWindowPlanAllowedAsync(planUrl, storeId);
        }
        finally
        {
            await CleanupCoverageAndDerivedStoreAsync(id, jobResult);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    [Endpoint("POST /api/v1/admin/multidim-coverages/{id}/refresh")]
    public async Task Refresh_UsesRecordedStoreId_KeepsVersionStableAcrossUnchangedRefreshAndAdvancesOnChange()
    {
        var envelope = LoadPinnedEnvelopeJson();
        var (id, firstJob) = await RegisterAndCompleteScanAsync("version-stable", "fixtures/version-stable.nc", envelope);
        try
        {
            var firstLinks = firstJob.RootElement.GetProperty("coverage").GetProperty("derivedLinks");
            var storeId = firstLinks.GetProperty("zarrStoreId").GetInt64();
            var version1 = firstLinks.GetProperty("zarrVersion").GetString()!;

            await MutateZarrDescriptionInDatabaseAsync(storeId, "Completely unrelated operator description");
            using var afterRename = await FetchPublicScanDocumentAsync("/api/v1/datacubes/1/scan?coverageId=" + id);
            afterRename.RootElement.GetProperty("derivedLinks").GetProperty("zarrStoreId").GetInt64().Should().Be(storeId);
            afterRename.RootElement.GetProperty("derivedLinks").GetProperty("zarrVersion").GetString().Should().Be(version1);

            using var secondJob = await RefreshAndCompleteAsync(id, envelope);
            var secondLinks = secondJob.RootElement.GetProperty("coverage").GetProperty("derivedLinks");
            secondLinks.GetProperty("zarrStoreId").GetInt64().Should().Be(storeId);
            secondLinks.GetProperty("zarrVersion").GetString().Should().Be(version1);

            _zarrObjects[DerivedZarrRoot + "/sea_surface_temperature/1.0.0"] =
                [.. _zarrObjects[DerivedZarrRoot + "/sea_surface_temperature/1.0.0"], 0x00];
            using var thirdJob = await RefreshAndCompleteAsync(id, envelope);
            var thirdLinks = thirdJob.RootElement.GetProperty("coverage").GetProperty("derivedLinks");
            thirdLinks.GetProperty("zarrStoreId").GetInt64().Should().Be(storeId);
            thirdLinks.GetProperty("zarrVersion").GetString().Should().NotBe(version1);
        }
        finally
        {
            LoadRealDerivedZarrObjects(_zarrObjects);
            await CleanupCoverageAndDerivedStoreAsync(id, firstJob);
        }
    }

    private async Task<JsonDocument> FetchPublicScanDocumentAsync(string url)
    {
        using var response = await _publicClient.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }

    private static void AssertScanDocumentFieldsAndNoStorageLeaks(JsonDocument scanDoc)
    {
        var raw = scanDoc.RootElement.GetRawText();
        raw.Should().NotContain(FixtureBucket);
        raw.Should().NotContain(FixtureKey);
        raw.Should().NotContain(DerivedZarrRoot);
        raw.Should().NotContain("AwsS3");
        raw.Should().NotContain("/vsis3");

        var root = scanDoc.RootElement;
        root.GetProperty("schema").GetString().Should().Be("honua.multidim-scan/v1");
        root.GetProperty("srid").GetInt32().Should().Be(4326);
        root.GetProperty("yAxisAscending").GetBoolean().Should().BeTrue();
        root.GetProperty("omissions").GetArrayLength().Should().Be(0);
        root.GetProperty("conventions").GetProperty("cfVersion").GetString().Should().Be("1.8");
        root.GetProperty("conventions").GetProperty("temporal").GetProperty("calendar").GetString().Should().Be("gregorian");
        root.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("path").GetString())
            .Should().Equal("/", "/diagnostics");
        root.GetProperty("variables").EnumerateArray().Select(v => v.GetProperty("name").GetString())
            .Should().Equal("sea_surface_temperature", "quality_flag");
    }

    private async Task AssertCoverageJsonSubsetAsync(string ogcCoveragesUrl, string datetime, double[] expectedValues)
    {
        var requestUrl = $"{ogcCoveragesUrl}?properties=sea_surface_temperature&subset=latitude(37.75:37.80),longitude(-122.45:-122.40)&datetime={Uri.EscapeDataString(datetime)}&f=covjson";
        using var response = await _publicClient.GetAsync(requestUrl);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/prs.coverage+json");

        using var cov = JsonDocument.Parse(body);
        var values = cov.RootElement.GetProperty("ranges").GetProperty("sea_surface_temperature")
            .GetProperty("values").EnumerateArray().Select(v => v.GetDouble()).ToArray();
        values.Should().Equal(expectedValues);
    }

    private async Task AssertWindowPlanAllowedAsync(string planUrl, long expectedStoreId)
    {
        var fullPlanUrl = $"{planUrl}&bbox=-122.475,37.725,-122.375,37.825&crs=EPSG:4326&variable=sea_surface_temperature&datetime=2024-01-02T00:00:00Z";
        using var response = await _publicClient.GetAsync(fullPlanUrl);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        using var plan = JsonDocument.Parse(body);
        plan.RootElement.GetProperty("decision").GetProperty("outcome").GetString().Should().Be("allow");
        plan.RootElement.GetProperty("store_selection").GetProperty("store_id").GetString()
            .Should().Be(expectedStoreId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task CleanupCoverageAndDerivedStoreAsync(long coverageId, JsonDocument jobDoc)
    {
        var storeIdToDelete = jobDoc.RootElement.TryGetProperty("coverage", out var cov)
            && cov.TryGetProperty("derivedLinks", out var dl)
            && dl.ValueKind == JsonValueKind.Object
            && dl.TryGetProperty("zarrStoreId", out var sid)
            ? (long?)sid.GetInt64()
            : null;
        jobDoc.Dispose();
        await _adminClient.DeleteAsync($"{AdminRoute}/{coverageId}");
        if (storeIdToDelete.HasValue)
        {
            await _adminClient.DeleteAsync($"/api/v1/admin/zarr-stores/{storeIdToDelete.Value}");
        }
    }

    private async Task<(long Id, JsonDocument JobDoc)> RegisterAndCompleteScanAsync(
        string name,
        string objectKey,
        string envelopeJson)
    {
        var id = await RegisterCoverageAsync(name, objectKey);
        var jobDoc = await RefreshAndCompleteAsync(id, envelopeJson);
        return (id, jobDoc);
    }

    private async Task<long> RegisterCoverageAsync(string name, string objectKey)
    {
        var response = await _adminClient.PostAsJsonAsync(AdminRoute, new
        {
            layerId = 1,
            name,
            format = "NetCdf4",
            provider = "AwsS3",
            bucket = FixtureBucket,
            objectKey,
            variables = Array.Empty<string>(),
        });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private async Task<string> DispatchRefreshAsync(long id)
    {
        using var refresh = await _adminClient.PostAsync($"{AdminRoute}/{id}/refresh", null);
        var body = await refresh.Content.ReadAsStringAsync();
        refresh.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("jobId").GetString()!;
    }

    private async Task<JsonDocument> RefreshAndCompleteAsync(long id, string envelopeJson)
    {
        var jobId = await DispatchRefreshAsync(id);
        var job = (await _jobStore.GetAsync(jobId))!;
        var artifact = "data:application/json;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(envelopeJson));
        await _jobStore.SetAsync(job with
        {
            Status = ExecutionJobStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow,
            ArtifactReferences = [artifact],
        });

        using var statusResp = await _adminClient.GetAsync($"{AdminRoute}/jobs/{jobId}");
        var body = await statusResp.Content.ReadAsStringAsync();
        statusResp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }

    private async Task MutateZarrDescriptionInDatabaseAsync(long zarrStoreId, string newDescription)
    {
        var dataSource = _fixture.Services.GetRequiredService<NpgsqlDataSource>();
        await using var conn = await dataSource.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(
            "UPDATE honua.zarr_store_catalog SET description = @desc WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("desc", newDescription);
        cmd.Parameters.AddWithValue("id", zarrStoreId);
        (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static void AssertPinnedNetCdfSha256()
    {
        var path = Path.Join(ResolveFixtureDirectory(), "sea-surface-temperature-groups.nc");
        var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        actual.Should().Be(PinnedNetCdfSha256);
    }

    private static string LoadPinnedEnvelopeJson()
        => File.ReadAllText(Path.Join(ResolveFixtureDirectory(), "gdal-scan-envelope.json"));

    private static void LoadRealDerivedZarrObjects(Dictionary<string, byte[]> target)
    {
        var zarrDir = Path.Join(ResolveFixtureDirectory(), "sea-surface-temperature-groups.zarr");
        foreach (var file in Directory.EnumerateFiles(zarrDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(zarrDir, file).Replace('\\', '/');
            target[DerivedZarrRoot + "/" + rel] = File.ReadAllBytes(file);
        }
    }

    private static string ResolveFixtureDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Join(dir.FullName, "Honua.sln")))
            {
                return Path.Join(dir.FullName, "tests", "fixtures", "raster", "multidim");
            }
        }

        throw new DirectoryNotFoundException("Could not locate Honua.sln for multidimensional fixture.");
    }
}

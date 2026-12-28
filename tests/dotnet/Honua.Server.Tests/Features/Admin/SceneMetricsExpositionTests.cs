// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Scene;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class SceneMetricsExpositionTests : IAsyncLifetime
{
    private const string AdminPassword = "scene-metrics-scrape-admin-key";
    private const string SigningKey = "scene-metrics-signing-key-aBcD1234ZxYw5678";
    private const string PublicSceneId = "metrics-probe-public-9a7f";
    private const string ProtectedSceneId = "metrics-probe-protected-4c2e";
    private const string SampleObj = "v -5 0 -5\nv 5 0 -5\nv 5 0 5\nv -5 10 0\nf 1 2 4\nf 2 3 4\nf 3 1 4\n";

    private static readonly Regex LabelPairRegex = new(
        @"(?<key>[a-zA-Z_][a-zA-Z0-9_]*)=""(?<value>(?:[^""\\]|\\.)*)""",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedSceneLabels = new(StringComparer.Ordinal)
    {
        "source_kind",
        "outcome",
        "limit",
        "state",
        "origin",
        "operation",
        "surface",
        "access_tier",
        "cache_outcome",
        "le",
        "otel_scope_name",
        "otel_scope_version",
    };

    private readonly string _outputRoot = Path.Join(Path.GetTempPath(), $"scene-metrics-{Guid.NewGuid():N}");
    private readonly WebAppFixture _fixture;
    private HttpClient _adminClient = null!;
    private HttpClient _anonymousClient = null!;

    public SceneMetricsExpositionTests()
        => _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .WithTestLicense(HonuaEdition.Enterprise)
            .UsePrivateDatabase()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
                builder.UseSetting("Honua:SceneAccessSigning:SigningKey", SigningKey);
                builder.UseSetting("SceneGeneration:OutputRoot", _outputRoot);
                builder.UseSetting("Capabilities:Experimental:scene.catalog:Enabled", "true");
                builder.UseSetting("Capabilities:Experimental:serve.3d-tiles-scene:Enabled", "true");
            });

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _adminClient = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        _anonymousClient = _fixture.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _adminClient.Dispose();
        _anonymousClient.Dispose();
        await _fixture.DisposeAsync();
        if (Directory.Exists(_outputRoot))
        {
            Directory.Delete(_outputRoot, recursive: true);
        }
    }

    [IntegrationTest]
    [Endpoint("GET /metrics")]
    [Endpoint("POST /api/v1/admin/scenes/ingest/model")]
    [Endpoint("GET /scenes/{sceneId}/tileset.json")]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task MetricsScrape_ExportsAllSceneSeries_WithClosedEnumLabelsOnly()
    {
        (await PostPublicModelAsync(PublicSceneId, latitude: "21.3069")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await PostProtectedModelAsync(ProtectedSceneId, latitude: "21.3069")).StatusCode.Should().Be(HttpStatusCode.Created);
        (await PostPublicModelAsync("invalid-scene-999", latitude: "999")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await ExercisePublicCachingAndRangeAsync();
        var token = await ExerciseProtectedEnvelopeDeliveryAsync();

        var sampler = _fixture.Services.GetServices<IHostedService>().OfType<SceneUsageSampler>().Single();
        await sampler.SampleAsync(CancellationToken.None);

        var sceneSampleLines = await ScrapeSceneMetricsAsync();
        AssertAllRequiredSeriesPresent(sceneSampleLines);
        AssertNoSensitiveIdentifiersInLabels(sceneSampleLines, token);
    }

    private async Task ExercisePublicCachingAndRangeAsync()
    {
        using var firstTileset = await _anonymousClient.GetAsync($"/scenes/{PublicSceneId}/tileset.json");
        firstTileset.StatusCode.Should().Be(HttpStatusCode.OK);
        var etag = firstTileset.Headers.ETag!.ToString();

        using var cachedTileset = await _anonymousClient.GetAsync($"/scenes/{PublicSceneId}/tileset.json");
        cachedTileset.StatusCode.Should().Be(HttpStatusCode.OK);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, $"/scenes/{PublicSceneId}/tileset.json");
        conditional.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var notModified = await _anonymousClient.SendAsync(conditional);
        notModified.StatusCode.Should().Be(HttpStatusCode.NotModified);

        using var ranged = new HttpRequestMessage(HttpMethod.Get, $"/scenes/{PublicSceneId}/model_0000.glb");
        ranged.Headers.TryAddWithoutValidation("Range", "bytes=0-15");
        using var partial = await _anonymousClient.SendAsync(ranged);
        partial.StatusCode.Should().Be(HttpStatusCode.PartialContent);
    }

    private async Task<string> ExerciseProtectedEnvelopeDeliveryAsync()
    {
        using var envelopeResp = await _adminClient.PostAsync($"/scenes/{ProtectedSceneId}/access-envelope", content: null);
        envelopeResp.StatusCode.Should().Be(HttpStatusCode.OK);
        using var envelopeDoc = JsonDocument.Parse(await envelopeResp.Content.ReadAsStringAsync());
        var token = envelopeDoc.RootElement.GetProperty("token").GetString()!;

        using var protectedTileset = await _anonymousClient.GetAsync(
            $"/scenes/{ProtectedSceneId}/tileset.json?token={Uri.EscapeDataString(token)}");
        protectedTileset.StatusCode.Should().Be(HttpStatusCode.OK);
        return token;
    }

    private async Task<string[]> ScrapeSceneMetricsAsync()
    {
        using var scrape = await _adminClient.GetAsync("/metrics");
        scrape.StatusCode.Should().Be(HttpStatusCode.OK);
        var exposition = await scrape.Content.ReadAsStringAsync();

        return exposition
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => !line.StartsWith('#') && line.StartsWith("honua_scene_", StringComparison.Ordinal))
            .ToArray();
    }

    private static void AssertAllRequiredSeriesPresent(string[] sceneSampleLines)
    {
        AssertSeriesExported(sceneSampleLines, "honua_scene_validation_total", "source_kind=\"model\"", "outcome=\"valid\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_validation_total", "source_kind=\"model\"", "outcome=\"invalid\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_validation_duration_ms_count", "source_kind=\"model\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_tiling_cpu_ms_count", "source_kind=\"model\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_job_peak_scratch_bytes_count", "source_kind=\"model\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_origin_requests_total", "origin=\"local\"", "operation=\"read\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_origin_requests_total", "origin=\"local\"", "operation=\"range_read\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_origin_bytes_total", "origin=\"local\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_egress_bytes_total", "surface=\"tileset\"", "access_tier=\"public\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_egress_bytes_total", "surface=\"tileset\"", "access_tier=\"protected\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_egress_bytes_total", "surface=\"asset\"", "access_tier=\"public\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_cache_responses_total", "cache_outcome=\"miss\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_cache_responses_total", "cache_outcome=\"hit\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_cache_responses_total", "cache_outcome=\"not_modified\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_cache_responses_total", "cache_outcome=\"bypass\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_stored_bytes", "state=\"active\"");
        AssertSeriesExported(sceneSampleLines, "honua_scene_stored_scenes", "state=\"active\"");
    }

    private void AssertNoSensitiveIdentifiersInLabels(string[] sceneSampleLines, string token)
    {
        foreach (var line in sceneSampleLines)
        {
            line.Should().NotContain(PublicSceneId);
            line.Should().NotContain(ProtectedSceneId);
            line.Should().NotContain("model_0000.glb");
            line.Should().NotContain(token);
            line.Should().NotContain(_outputRoot);

            foreach (Match pair in LabelPairRegex.Matches(line))
            {
                AllowedSceneLabels.Should().Contain(
                    pair.Groups["key"].Value,
                    "unexpected label key in exported scene metric line: {0}",
                    line);
            }
        }
    }

    private static void AssertSeriesExported(string[] lines, string seriesPrefix, params string[] requiredSubstrings)
    {
        lines.Should().Contain(
            line => (line.StartsWith(seriesPrefix + "{", StringComparison.Ordinal)
                     || line.StartsWith(seriesPrefix + " ", StringComparison.Ordinal))
                && requiredSubstrings.All(part => line.Contains(part, StringComparison.Ordinal)),
            "expected Prometheus series '{0}' matching [{1}] in /metrics exposition",
            seriesPrefix,
            string.Join(", ", requiredSubstrings));
    }

    private Task<HttpResponseMessage> PostPublicModelAsync(string sceneId, string latitude)
        => PostModelAsync(sceneId, SceneAccessTier.Public, latitude);

    private Task<HttpResponseMessage> PostProtectedModelAsync(string sceneId, string latitude)
        => PostModelAsync(sceneId, SceneAccessTier.Protected, latitude);

    private async Task<HttpResponseMessage> PostModelAsync(string sceneId, SceneAccessTier accessTier, string latitude)
    {
        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes(SampleObj)), "file", "tower.obj" },
            { new StringContent(sceneId), "sceneId" },
            { new StringContent("Secret Org Private Site " + sceneId), "displayName" },
            { new StringContent("-157.8581"), "longitude" },
            { new StringContent(latitude), "latitude" },
            { new StringContent(accessTier == SceneAccessTier.Protected ? "true" : "false"), "requiresAuth" },
        };
        return await _adminClient.PostAsync("/api/v1/admin/scenes/ingest/model", form);
    }
}

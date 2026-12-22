// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Server.Tests.Features.Infrastructure.Scene;
using Honua.Server.Tests.Features.Protocols.Scene;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Xunit;

namespace Honua.Protocols.Scene.ComponentTests;

[Protocol(ProtocolNames.Scene)]
public sealed class SceneObjectOriginAccessTests : IAsyncLifetime
{
    private const string Asset = "/scenes/vault/tiles/0.b3dm";
    private const string StoredKey = "scenes/vault/tiles/0.b3dm";
    private const int LargeAssetBytes = 8 * 1024 * 1024;
    private static readonly TimeSpan StreamReleaseTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StreamReleasePoll = TimeSpan.FromMilliseconds(50);
    private SceneObjectOriginHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await SceneObjectOriginHost.StartAsync();
        _host.Store.Put(StoredKey, [1, 2, 3, 4]);
    }

    public Task DisposeAsync() => _host.DisposeAsync().AsTask();

    [IntegrationTheory]
    [InlineData(TokenCarrier.Header)]
    [InlineData(TokenCarrier.Query)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_ValidEnvelope_IsProxiedAndNeverShared(TokenCarrier carrier)
    {
        var token = await IssueTokenAsync("vault");

        using var full = await GetAssetAsync(token, carrier);
        using var range = await GetAssetAsync(token, carrier, range: "bytes=0-1");

        full.StatusCode.Should().Be(HttpStatusCode.OK);
        range.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        foreach (var response in new[] { full, range })
        {
            response.Headers.Location.Should().BeNull();
            AssertNeverShared(response);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/copc")]
    public async Task GetSceneCopc_ValidEnvelopeRange_Returns206AndIsNeverShared()
    {
        _host.Store.Put("scenes/vault-cloud/cloud.copc.laz", [1, 2, 3, 4, 5, 6, 7, 8]);
        var token = await IssueTokenAsync("vault-cloud");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/scenes/vault-cloud/copc?token={Uri.EscapeDataString(token)}");
        request.Headers.Add("Range", "bytes=2-5");
        using var response = await _host.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Content.Headers.ContentRange!.ToString().Should().Be("bytes 2-5/8");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(3, 4, 5, 6);
        AssertNeverShared(response);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_ValidEnvelopeNotModifiedOrUnsatisfiable_IsNeverShared()
    {
        var token = await IssueTokenAsync("vault");
        using var full = await GetAssetAsync(token, TokenCarrier.Header);

        using var conditional = new HttpRequestMessage(HttpMethod.Get, Asset);
        conditional.Headers.Add("X-Honua-Token", token);
        conditional.Headers.IfNoneMatch.Add(full.Headers.ETag!);
        using var notModified = await _host.Client.SendAsync(conditional);
        using var unsatisfiable = await GetAssetAsync(token, TokenCarrier.Header, range: "bytes=10-20");

        notModified.StatusCode.Should().Be(HttpStatusCode.NotModified);
        unsatisfiable.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        AssertNeverShared(notModified);
        AssertNeverShared(unsatisfiable);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_ClientAbandonsTheBody_ReleasesTheProviderStream()
    {
        _host.Store.Put(StoredKey, new byte[LargeAssetBytes]);
        var token = await IssueTokenAsync("vault");

        using (var request = new HttpRequestMessage(HttpMethod.Get, Asset))
        {
            request.Headers.Add("X-Honua-Token", token);
            using var response = await _host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            await using var body = await response.Content.ReadAsStreamAsync();
            await body.ReadExactlyAsync(new byte[1]);
        }

        var deadline = DateTime.UtcNow + StreamReleaseTimeout;
        while (_host.Store.OpenContentStreams > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(StreamReleasePoll);
        }

        _host.Store.OpenContentStreams.Should().Be(0);
    }

    [IntegrationTheory]
    [InlineData(TokenCarrier.Header)]
    [InlineData(TokenCarrier.Query)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_UnusableEnvelope_NeverReachesTheStore(TokenCarrier carrier)
    {
        var expired = await IssueTokenAsync("vault");
        _host.Clock.Advance(TimeSpan.FromHours(1));
        var refreshed = await IssueTokenAsync("vault");
        var otherScene = await IssueTokenAsync("annex");

        (await StatusOfAsync(token: null, carrier)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusOfAsync(expired, carrier)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusOfAsync(refreshed[..^1] + (refreshed[^1] == '0' ? '1' : '0'), carrier)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusOfAsync(otherScene, carrier)).Should().Be(HttpStatusCode.Forbidden);
        _host.Store.MetadataReads.Should().BeEmpty();

        (await StatusOfAsync(refreshed, carrier)).Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("POST /scenes/{sceneId}/access-envelope")]
    public async Task IssueAccessEnvelope_SpoofedHostHeaders_KeepTheConfiguredScope()
    {
        using var envelope = await IssueEnvelopeAsync("vault", SpoofHost);

        var scope = envelope.RootElement.GetProperty("assetScopes").EnumerateArray().Should().ContainSingle().Subject;
        scope.GetProperty("host").GetString().Should().Be("gis.example.test");
        envelope.RootElement.GetRawText().Should().NotContain("attacker");

        Permits(scope, "https://gis.example.test/scenes/vault/tiles/0.b3dm").Should().BeTrue();
        Permits(scope, "https://attacker.example.test/scenes/vault/tiles/0.b3dm").Should().BeFalse("another origin");
        Permits(scope, "https://gis.example.test/scenes/vault-public/0.b3dm").Should().BeFalse("a sibling scene");
        Permits(scope, "https://gis.example.test/scenes/vault/../annex/0.b3dm").Should().BeFalse("a path that leaves the scene");
        Permits(scope, "http://gis.example.test/scenes/vault/0.b3dm").Should().BeFalse("a downgraded scheme");
        Permits(scope, "https://gis.example.test:8443/scenes/vault/0.b3dm").Should().BeFalse("another port");
        Permits(scope, "https://user@gis.example.test/scenes/vault/0.b3dm").Should().BeFalse("user information");
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /api/scenes/{sceneId}/resolve")]
    public async Task ResolveScene_SpoofedHostHeaders_KeepTheConfiguredOrigin()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/scenes/city/resolve");
        SpoofHost(request);

        using var response = await _host.Client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain("https://gis.example.test/scenes/city/tileset.json").And.NotContain("attacker");
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_SuccessMissingAndFailedReads_DiscloseNoCredentialOrBucket()
    {
        var token = await IssueTokenAsync("vault");
        (await StatusOfAsync(token, TokenCarrier.Query)).Should().Be(HttpStatusCode.OK);
        (await StatusOfAsync(token + "x", TokenCarrier.Query)).Should().Be(HttpStatusCode.Unauthorized);
        using var missing = await _host.Client.GetAsync($"/scenes/vault/none.b3dm?token={Uri.EscapeDataString(token)}");
        _host.Store.ReadFailure = new IOException("SlowDown");
        using var failed = await GetAssetAsync(token, TokenCarrier.Query);

        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        failed.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        failed.Headers.ETag.Should().BeNull();
        (failed.Headers.CacheControl?.Public ?? false).Should().BeFalse();

        _host.Telemetry.Should().NotBeEmpty();
        var disclosed = string.Join('\n', _host.Telemetry)
            + await missing.Content.ReadAsStringAsync()
            + await failed.Content.ReadAsStringAsync();
        disclosed.Should().NotContain(token)
            .And.NotContain(SceneObjectOriginHost.SigningKey)
            .And.NotContain(SceneObjectOriginHost.AdminKey)
            .And.NotContain(PinnedSceneObjectStore.Bucket)
            .And.NotContainEquivalentOf("X-Amz-");
    }

    [UnitTest]
    public void SceneFixtures_HoldNoCredentialOrSignedAddress()
    {
        var scenes = Directory.GetParent(SceneFixturePaths.ResolveFixtureRoot())!.FullName;
        foreach (var file in Directory.EnumerateFiles(scenes, "*.json", SearchOption.AllDirectories))
        {
            File.ReadAllText(file).Should()
                .NotMatchRegex("(?i)x-amz-|AKIA[0-9A-Z]{16}|\\.s3[.-][a-z0-9.-]*amazonaws|[?&]sig=", file);
        }
    }

    private static void AssertNeverShared(HttpResponseMessage response)
    {
        response.Headers.CacheControl!.Public.Should().BeFalse();
        response.Headers.CacheControl.Private.Should().BeTrue();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
    }

    // What a client must check before it attaches the token, for the first request and again for every redirect target.
    private static bool Permits(JsonElement scope, string target)
    {
        var uri = new Uri(target);
        return uri.Scheme == scope.GetProperty("scheme").GetString()
            && uri.IdnHost == scope.GetProperty("host").GetString()
            && uri.Port == scope.GetProperty("port").GetInt32()
            && uri.UserInfo.Length == 0
            && uri.AbsolutePath.StartsWith(scope.GetProperty("pathPrefix").GetString()!, StringComparison.Ordinal);
    }

    private static void SpoofHost(HttpRequestMessage request)
    {
        request.Headers.Host = "attacker.example.test";
        request.Headers.Add("X-Forwarded-Host", "attacker.example.test");
    }

    private async Task<HttpStatusCode> StatusOfAsync(string? token, TokenCarrier carrier)
    {
        using var response = await GetAssetAsync(token, carrier);
        return response.StatusCode;
    }

    private async Task<HttpResponseMessage> GetAssetAsync(string? token, TokenCarrier carrier, string? range = null)
    {
        var query = token is not null && carrier == TokenCarrier.Query ? $"?token={Uri.EscapeDataString(token)}" : string.Empty;
        using var request = new HttpRequestMessage(HttpMethod.Get, Asset + query);
        if (token is not null && carrier == TokenCarrier.Header)
        {
            request.Headers.Add("X-Honua-Token", token);
        }

        if (range is not null)
        {
            request.Headers.Add("Range", range);
        }

        return await _host.Client.SendAsync(request);
    }

    private async Task<string> IssueTokenAsync(string sceneId)
    {
        using var envelope = await IssueEnvelopeAsync(sceneId);
        return envelope.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<JsonDocument> IssueEnvelopeAsync(string sceneId, Action<HttpRequestMessage>? alterRequest = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/scenes/{sceneId}/access-envelope");
        request.Headers.Add("X-API-Key", SceneObjectOriginHost.AdminKey);
        alterRequest?.Invoke(request);

        using var response = await _host.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body);
    }
}

// Where a request carries its scene access token.
public enum TokenCarrier
{
    Header,
    Query,
}

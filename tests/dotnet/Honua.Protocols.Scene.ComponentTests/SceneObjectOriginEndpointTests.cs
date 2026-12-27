// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Xunit;

namespace Honua.Protocols.Scene.ComponentTests;

[Protocol(ProtocolNames.Scene)]
public sealed class SceneObjectOriginEndpointTests : IAsyncLifetime
{
    private const string Tile = "tiles/deep/0.b3dm";
    private const int ArchiveEntryLimitBytes = 128 * 1024 * 1024;
    private static readonly byte[] TileBytes = [.. Enumerable.Range(0, 200).Select(i => (byte)i)];
    private SceneObjectOriginHost _host = null!;

    public async Task InitializeAsync()
    {
        _host = await SceneObjectOriginHost.StartAsync();
        _host.Put(".honua-manifest", "tileset.json");
        _host.Put(Tile, TileBytes);
        _host.Store.Put("scenes/cloud/cloud.copc.laz", TileBytes);
    }

    public Task DisposeAsync() => _host.DisposeAsync().AsTask();

    [IntegrationTheory]
    [InlineData("tileset.json", "application/json")]
    [InlineData("nested/sub-tileset.json", "application/json")]
    [InlineData("nested/deep/model.glb", "model/gltf-binary")]
    [InlineData("models/model.gltf", "model/gltf+json")]
    [InlineData("points/0.pnts", "application/octet-stream")]
    [InlineData("textures/roof.png", "image/png")]
    [InlineData("metadata/schema.json", "application/json")]
    [InlineData("styles/default.json", "application/json")]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_FreshReplica_ServesOnlyTheRequestedObject(string path, string mediaType)
    {
        _host.Put(path, "{\"uri\":\"https://other.example.test/a.glb\",\"root\":\"//x\"}");

        using var response = await _host.Client.GetAsync($"/scenes/city/{path}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(mediaType);
        response.Headers.CacheControl!.Public.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should()
            .Be("{\"uri\":\"https://other.example.test/a.glb\",\"root\":\"//x\"}", "asset URIs are never rewritten");
        _host.Store.MetadataReads.Should().Equal($"{_host.CityPrefix}/{path}");
        _host.Store.ContentReads.Select(read => read.Key).Should().Equal($"{_host.CityPrefix}/{path}");
        _host.HydratedScenes.Should().BeEmpty();
        Directory.Exists(_host.AssetRoot).Should().BeFalse();
    }

    [IntegrationTheory]
    [InlineData("bytes=10-19", 10, 10)]
    [InlineData("bytes=190-", 190, 10)]
    [InlineData("bytes=-5", 195, 5)]
    [InlineData("bytes=190-5000", 190, 10)]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_SatisfiableRange_Returns206AndReadsOnlyThoseBytes(string range, int start, int length)
    {
        using var response = await SendAsync(("Range", range));

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Content.Headers.ContentRange!.ToString().Should().Be($"bytes {start}-{start + length - 1}/200");
        response.Content.Headers.ContentLength.Should().Be(length);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(TileBytes[start..(start + length)]);
        _host.Store.ContentReads.Sum(read => read.Length).Should().Be(length);
    }

    [IntegrationTheory]
    [InlineData("bytes=0-1,5-6")]
    [InlineData("bytes=9-3")]
    [InlineData("items=0-1")]
    [InlineData("bytes=0-99")]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_RangeItDoesNotHonour_ReturnsTheWholeAsset(string range)
    {
        using var response = await SendAsync(("Range", range));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentRange.Should().BeNull();
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(TileBytes);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_GeneratedTileLargerThanAnImportedOneMayBe_IsServedWhole()
    {
        _host.Put("content.glb", new byte[ArchiveEntryLimitBytes + 1]);

        using var response = await _host.Client.GetAsync("/scenes/city/content.glb", HttpCompletionOption.ResponseHeadersRead);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var body = await response.Content.ReadAsStreamAsync();
        (await CountBytesAsync(body)).Should().Be(ArchiveEntryLimitBytes + 1);
    }

    [IntegrationTheory]
    [InlineData("bytes=200-")]
    [InlineData("bytes=-0")]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_UnsatisfiableRange_Returns416WithTheAssetLength(string range)
    {
        using var response = await SendAsync(("Range", range));

        response.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        response.Content.Headers.ContentRange!.ToString().Should().Be("bytes */200");
        _host.Store.ContentReads.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_IfRange_ResumesOnlyTheCurrentRevision()
    {
        using var first = await SendAsync();
        var etag = first.Headers.ETag!.ToString();

        using var current = await SendAsync(("Range", "bytes=0-3"), ("If-Range", etag));
        using var stale = await SendAsync(("Range", "bytes=0-3"), ("If-Range", "\"old\""));
        using var weak = await SendAsync(("Range", "bytes=0-3"), ("If-Range", $"W/{etag}"));

        current.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        stale.StatusCode.Should().Be(HttpStatusCode.OK);
        weak.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_ConditionalAndHeadRequests_ReadNoContent()
    {
        using var failed = await SendAsync(("If-Match", "\"old\""));
        using var first = await SendAsync();
        _host.Store.ContentReads.Clear();

        using var byETag = await SendAsync(("If-None-Match", first.Headers.ETag!.ToString()));
        using var byDate = await SendAsync(("If-Modified-Since", first.Content.Headers.LastModified!.Value.ToString("R")));
        using var head = await _host.Client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/scenes/city/{Tile}"));

        byETag.StatusCode.Should().Be(HttpStatusCode.NotModified);
        byDate.StatusCode.Should().Be(HttpStatusCode.NotModified);
        failed.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        head.Content.Headers.ContentLength.Should().Be(TileBytes.Length);
        head.Headers.ETag.Should().Be(first.Headers.ETag);
        _host.Store.ContentReads.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_RepublishedUnderANewPrefix_ServesTheNewRevision()
    {
        using var before = await SendAsync(("Range", "bytes=0-1"));
        _host.CityPrefix = "scenes/city/rev-2";
        _host.Put(Tile, [7, 8, 9]);

        using var after = await SendAsync(("Range", "bytes=0-1"), ("If-None-Match", before.Headers.ETag!.ToString()));

        after.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        after.Headers.ETag.Should().NotBe(before.Headers.ETag);
        (await after.Content.ReadAsByteArrayAsync()).Should().Equal(7, 8);
    }

    [IntegrationTheory]
    [InlineData("city/" + Tile, "bytes=0-3")]
    [InlineData("city/" + Tile, null)]
    [InlineData("cloud/copc", "bytes=0-3")]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_ReplacedDuringTheRead_AsksTheClientToRetry(string address, string? range)
    {
        _host.Store.AfterMetadataRead = key => _host.Store.Put(key, [1]);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/scenes/{address}");
        request.Headers.TryAddWithoutValidation("Range", range);
        using var response = await _host.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.ETag.Should().BeNull();
        response.Content.Headers.LastModified.Should().BeNull();
        response.Content.Headers.ContentRange.Should().BeNull();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/{*assetPath}")]
    public async Task GetSceneAsset_MissingInternalOrTraversingPath_IsRefused()
    {
        using var missing = await _host.Client.GetAsync("/scenes/city/tiles/none.b3dm");
        using var manifest = await _host.Client.GetAsync("/scenes/city/.honua-manifest");
        using var traversal = await _host.Client.GetAsync("/scenes/city/..%2F..%2Fsecret");

        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.Headers.ETag.Should().BeNull();
        manifest.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        traversal.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _host.Store.ContentReads.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /scenes/{sceneId}/copc")]
    public async Task GetSceneCopc_RangeItCannotHonour_StaysRefused()
    {
        using var honoured = await SendToAsync("/scenes/cloud/copc", ("Range", "bytes=0-3"));
        using var tooLong = await SendToAsync("/scenes/cloud/copc", ("Range", "bytes=0-99"));
        using var multiple = await SendToAsync("/scenes/cloud/copc", ("Range", "bytes=0-1,5-6"));

        honoured.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        tooLong.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        multiple.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
    }

    [IntegrationTheory]
    [InlineData("/scenes/{0}/SceneServer", true)]
    [InlineData("/scenes/{0}/SceneServer/layers/0/nodes/1/geometries/0", true)]
    [InlineData("/scenes/{0}/SceneServer/layers/0/nodes/1/attributes/f_0/0", true)]
    [InlineData("/scenes/{0}/exports/openusd/stage.usda", false)]
    [InlineData("/scenes/{0}/tileset.json", false)]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /scenes/{sceneId}/SceneServer")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/geometries/{geometryId:int}")]
    [Endpoint("GET /scenes/{sceneId}/SceneServer/layers/{layerId:int}/nodes/{nodeId:int}/attributes/{fieldKey}/{attributeId:int}")]
    public async Task SceneRoutes_HydrateOnlyForFileReadersAndOnlyAfterAuthorization(string route, bool hydrates)
    {
        _host.Put("tileset.json", """{"asset":{"version":"1.1"}}""");

        using var denied = await _host.Client.GetAsync(string.Format(null, route, "vault"));
        denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _host.HydratedScenes.Should().BeEmpty();

        using var served = await _host.Client.GetAsync(string.Format(null, route, "city"));
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.HydratedScenes.IsEmpty.Should().Be(!hydrates);
    }

    private static async Task<long> CountBytesAsync(Stream body)
    {
        var buffer = new byte[81_920];
        long total = 0;
        while (await body.ReadAsync(buffer) is > 0 and var read)
        {
            total += read;
        }

        return total;
    }

    private Task<HttpResponseMessage> SendAsync(params (string Name, string Value)[] headers)
        => SendToAsync($"/scenes/city/{Tile}", headers);

    private async Task<HttpResponseMessage> SendToAsync(string address, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value).Should().BeTrue();
        }

        return await _host.Client.SendAsync(request);
    }
}

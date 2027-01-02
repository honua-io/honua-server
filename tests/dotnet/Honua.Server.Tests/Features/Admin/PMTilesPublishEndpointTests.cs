// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Tiles.PMTiles;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Protocols.Tiles.PMTilesProxy;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Formats;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Admin;

// Tile operations run as execution jobs, so these hosts compose the job store, queue and worker.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Tile)]
public sealed class PMTilesPublishEndpointTests(PMTilesPublishEndpointTests.TileHost host) : IClassFixture<PMTilesPublishEndpointTests.TileHost>
{
    private readonly WebAppFixture _fixture = host.Fixture;
    private readonly HttpClient _client = host.Client;

    // One host per class: every case starts its own jobs and reads them back by id, and the job
    // lists are only checked for the case's own jobs, so cases share the host and its job substrate.
    public sealed class TileHost : IAsyncLifetime
    {
        internal WebAppFixture Fixture { get; } = new WebAppFixture().WithProductionJobSubstrate();

        internal HttpClient Client { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            // The shared test host otherwise authenticates every caller as an admin API key,
            // which hides a restricted source-layer denial.
            Fixture.ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            });
            await Fixture.InitializeAsync();
            await Fixture.Postgres.DataSource.ClearJobSubstrateAsync();
            Client = Fixture.CreateAdminClient();
        }

        public async Task DisposeAsync()
        {
            Client?.Dispose();
            await Fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    [Endpoint("HEAD /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_ConditionalReads_HonorValidatorsBeforeRanges()
    {
        var artifactId = await PublishArchiveAsync();
        var url = $"/api/v1/tiles/pmtiles/{artifactId}";
        await ArtifactHttpAssertions.AssertConditionalReadsAsync(_client, url);
        await ArtifactHttpAssertions.AssertIgnoredRangeServesWholeLargeArtifactAsync(
            _client, url, _fixture.GetOptionalService<ICloudFileStorage>()!,
            artifactId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task PublishArchive_Republish_PreservesLogicalArtifactIdAndObjectKey()
    {
        string? firstId = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var jobId = await StartPublishJobAsync();
            var (status, json) = await WaitForJobCompletionAsync(jobId);
            using var result = json;
            status.Should().Be(OperationStatus.Completed);
            var descriptor = GetPropertyCaseInsensitive(result!.RootElement, "publishedArtifact");
            var id = GetPropertyCaseInsensitive(descriptor, "artifactId").GetString()!;
            var objectKey = GetPropertyCaseInsensitive(descriptor, "objectKey").GetString()!;
            objectKey.Should().Be(id, "the logical key must not expose a physical generation filename");
            firstId ??= id;
            id.Should().Be(firstId);
            objectKey.Should().NotContain(".honua-");
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task StartJob_PublishOperation_ReturnsAccepted()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs", new
        {
            operation = "publish",
            serviceId = WebAppFixture.TestServiceId,
            layerId = WebAppFixture.TestLayerId,
            minZoom = 0,
            maxZoom = 1
        });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        GetPropertyCaseInsensitive(json.RootElement, "jobId").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task StartJob_PublishWithoutLayerId_ReturnsBadRequest()
    {
        using var content = new StringContent("""{"operation":"publish"}""", System.Text.Encoding.UTF8, "application/json");
        var response = await _client.PostAsync(
            "/api/v1/admin/tile-operations/jobs",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/tile-operations/jobs/{jobId}")]
    public async Task GetJobStatus_PublishJob_ReturnsPublishedArtifactDescriptor()
    {
        var jobId = await StartPublishJobAsync();
        var (status, finalJson) = await WaitForJobCompletionAsync(jobId);

        status.Should().NotBeNull("publish job should have completed within timeout");

        var root = finalJson!.RootElement;
        GetPropertyCaseInsensitive(root, "operation").GetString().Should().Be("publish");

        if (status == OperationStatus.Completed)
        {
            var descriptor = GetPropertyCaseInsensitive(root, "publishedArtifact");
            descriptor.ValueKind.Should().Be(JsonValueKind.Object);
            GetPropertyCaseInsensitive(descriptor, "artifactId").GetString().Should().NotBeNullOrWhiteSpace();
            GetPropertyCaseInsensitive(descriptor, "objectKey").GetString().Should().NotBeNullOrWhiteSpace();
            GetPropertyCaseInsensitive(descriptor, "contentType").GetString().Should().Be("application/vnd.pmtiles");
            GetPropertyCaseInsensitive(descriptor, "sizeBytes").GetInt64().Should().BeGreaterThan(0);
            GetPropertyCaseInsensitive(descriptor, "urlStrategy").GetString().Should().NotBeNullOrWhiteSpace();
            GetPropertyCaseInsensitive(descriptor, "accessUrl").GetString().Should().NotBeNullOrWhiteSpace();
            GetPropertyCaseInsensitive(descriptor, "minZoom").GetInt32().Should().BeGreaterOrEqualTo(0);
            GetPropertyCaseInsensitive(descriptor, "maxZoom").GetInt32().Should().BeGreaterOrEqualTo(0);
            GetPropertyCaseInsensitive(descriptor, "bounds").ValueKind.Should().Be(JsonValueKind.Array);
        }

        finalJson.Dispose();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_RangeRequest_Returns206WithRangeHeaders()
    {
        var jobId = await StartPublishJobAsync();
        var (status, finalJson) = await WaitForJobCompletionAsync(jobId);
        status.Should().Be(OperationStatus.Completed, "publish job must complete to test the proxy");

        var artifactId = GetPropertyCaseInsensitive(
            GetPropertyCaseInsensitive(finalJson!.RootElement, "publishedArtifact"),
            "artifactId").GetString()!;
        finalJson.Dispose();

        using var rangeRequest = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tiles/pmtiles/{artifactId}");
        rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 6);

        using var rangeResponse = await _client.SendAsync(rangeRequest);

        rangeResponse.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        rangeResponse.Headers.AcceptRanges.Should().Contain("bytes");
        rangeResponse.Content.Headers.ContentRange.Should().NotBeNull();
        rangeResponse.Content.Headers.ContentRange!.Unit.Should().Be("bytes");

        var bytes = await rangeResponse.Content.ReadAsByteArrayAsync();
        bytes.Length.Should().Be(7);
        bytes[..7].Should().BeEquivalentTo("PMTiles"u8.ToArray(), "PMTiles archive header should appear at offset 0");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_InteriorTileRange_ReturnsExactlyThatTilesBytes()
    {
        var artifactId = await PublishArchiveAsync();

        var whole = await _client.GetByteArrayAsync($"/api/v1/tiles/pmtiles/{artifactId}");
        whole.Length.Should().BeGreaterThan(PMTilesHeader.HeaderSize);

        var header = PMTilesHeader.ReadFrom(whole);
        var rootRaw = whole.AsSpan(
            checked((int)header.RootDirectoryOffset),
            checked((int)header.RootDirectoryLength)).ToArray();
        var entries = PMTilesDirectory.DeserializeEntries(
            PMTilesDirectory.Decompress(rootRaw, header.InternalCompression));

        var entry = entries.FirstOrDefault(candidate => candidate.RunLength > 0 && candidate.Length > 0);
        entry.Length.Should().BeGreaterThan(0, "the published archive must contain at least one tile");

        var start = checked((long)(header.TileDataOffset + entry.Offset));
        var end = start + entry.Length - 1;
        start.Should().BeGreaterThan(
            PMTilesHeader.HeaderSize,
            "the window under test must be interior tile data, not the header prefix");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tiles/pmtiles/{artifactId}");
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);

        using var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        var contentRange = response.Content.Headers.ContentRange;
        contentRange.Should().NotBeNull();
        contentRange!.Unit.Should().Be("bytes");
        contentRange.From.Should().Be(start);
        contentRange.To.Should().Be(end);
        contentRange.Length.Should().Be(whole.Length,
            "Content-Range must report the full archive length so a client can plan further reads");

        var ranged = await response.Content.ReadAsByteArrayAsync();
        var expected = whole.AsSpan(checked((int)start), checked((int)entry.Length)).ToArray();
        ranged.Should().Equal(expected, "a ranged read must return exactly that tile's bytes");

        // And the bytes really are a tile: the published archive stores MVT, so a tile that
        // decompresses (when compressed) must be non-empty payload rather than padding.
        var payload = header.TileCompression == PMTilesCompression.None
            ? ranged
            : PMTilesDirectory.Decompress(ranged, header.TileCompression);
        payload.Should().NotBeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_ServedArchive_IsReadableAsAWholePMTilesArchive()
    {
        var artifactId = await PublishArchiveAsync();

        var whole = await _client.GetByteArrayAsync($"/api/v1/tiles/pmtiles/{artifactId}");

        // Parse the served bytes the way an independent reader would: magic, then header, then
        // the root directory, then a tile located by coordinate.
        whole[..7].Should().Equal("PMTiles"u8.ToArray());

        var header = PMTilesHeader.ReadFrom(whole);
        header.TileType.Should().Be(PMTilesTileType.Mvt, "the published archive must declare MVT tiles");
        header.AddressedTilesCount.Should().BeGreaterThan(0);
        checked((int)(header.TileDataOffset + header.TileDataLength)).Should().BeLessThanOrEqualTo(
            whole.Length, "the served archive must contain the whole tile-data section it declares");

        var rootRaw = whole.AsSpan(
            checked((int)header.RootDirectoryOffset),
            checked((int)header.RootDirectoryLength)).ToArray();
        var entries = PMTilesDirectory.DeserializeEntries(
            PMTilesDirectory.Decompress(rootRaw, header.InternalCompression));
        entries.Should().NotBeEmpty("the served archive must expose a readable root directory");

        // Every directory entry must address bytes that are actually present in what was served.
        foreach (var entry in entries.Where(candidate => candidate.RunLength > 0))
        {
            var end = header.TileDataOffset + entry.Offset + entry.Length;
            end.Should().BeLessThanOrEqualTo((ulong)whole.Length,
                "entry for tileId {0} addresses bytes past the end of the served archive", entry.TileId);
        }
    }

    private async Task<string> PublishArchiveAsync()
    {
        var jobId = await StartPublishJobAsync();
        var (status, finalJson) = await WaitForJobCompletionAsync(jobId);
        status.Should().Be(OperationStatus.Completed, "publish job must complete to exercise the proxy");

        var artifactId = GetPropertyCaseInsensitive(
            GetPropertyCaseInsensitive(finalJson!.RootElement, "publishedArtifact"),
            "artifactId").GetString()!;
        finalJson.Dispose();
        return artifactId;
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_MissingArtifact_Returns404()
    {
        var response = await _client.GetAsync($"/api/v1/tiles/pmtiles/{Guid.NewGuid():N}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_UnsatisfiableRange_Returns416()
    {
        var jobId = await StartPublishJobAsync();
        var (status, finalJson) = await WaitForJobCompletionAsync(jobId);
        status.Should().Be(OperationStatus.Completed);
        var artifactId = GetPropertyCaseInsensitive(
            GetPropertyCaseInsensitive(finalJson!.RootElement, "publishedArtifact"),
            "artifactId").GetString()!;
        finalJson.Dispose();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tiles/pmtiles/{artifactId}");
        request.Headers.TryAddWithoutValidation("Range", "bytes=99999999999-100000000000");

        using var response = await _client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
    }

    [IntegrationTest]
    [Endpoint("HEAD /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_HeadRequest_Returns200WithContentLengthAndNoBody()
    {
        var jobId = await StartPublishJobAsync();
        var (status, finalJson) = await WaitForJobCompletionAsync(jobId);
        status.Should().Be(OperationStatus.Completed, "publish job must complete to test HEAD probes");
        var descriptor = GetPropertyCaseInsensitive(finalJson!.RootElement, "publishedArtifact");
        var artifactId = GetPropertyCaseInsensitive(descriptor, "artifactId").GetString()!;
        var sizeBytes = GetPropertyCaseInsensitive(descriptor, "sizeBytes").GetInt64();
        finalJson.Dispose();

        using var headRequest = new HttpRequestMessage(HttpMethod.Head, $"/api/v1/tiles/pmtiles/{artifactId}");
        using var headResponse = await _client.SendAsync(headRequest);

        headResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        headResponse.Headers.AcceptRanges.Should().Contain("bytes");
        headResponse.Content.Headers.ContentLength.Should().Be(sizeBytes);
        var body = await headResponse.Content.ReadAsByteArrayAsync();
        body.Length.Should().Be(0, "HEAD responses must not transfer a body");
    }

    [IntegrationTest]
    [Endpoint("HEAD /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_HeadMissingArtifact_Returns404()
    {
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, $"/api/v1/tiles/pmtiles/{Guid.NewGuid():N}");
        using var response = await _client.SendAsync(headRequest);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    [Endpoint("HEAD /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_RestrictedOrRetiredSource_DoesNotServeArchiveBytes()
    {
        var artifactId = await PublishArchiveAsync();
        var url = $"/api/v1/tiles/pmtiles/{artifactId}";
        using var anonymous = _fixture.CreateClient();

        using (var warmRequest = new HttpRequestMessage(HttpMethod.Get, url))
        {
            warmRequest.Headers.Range = new RangeHeaderValue(0, 6);
            using var warm = await anonymous.SendAsync(warmRequest);
            warm.StatusCode.Should().Be(HttpStatusCode.PartialContent);
            (await warm.Content.ReadAsByteArrayAsync()).Should().Equal("PMTiles"u8.ToArray());
        }

        var initial = _fixture.GetCurrentV2GraphSnapshot();
        var source = PMTilesProxySourceResolver.ResolveForPublish(
            initial,
            WebAppFixture.TestServiceId,
            WebAppFixture.TestLayerId);
        source.Should().NotBeNull("the published archive must bind the current test layer");

        var restricted = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["admin"] };
        try
        {
            SetGraph(initial.Graph with
            {
                Resources = initial.Graph.Resources.Select(resource =>
                    resource.Metadata.Id == source!.Resource.Metadata.Id
                        ? resource with { AccessPolicy = restricted }
                        : resource).ToArray()
            });

            await AssertArchiveDeniedAsync(anonymous, HttpMethod.Get, url, withRange: true);
            await AssertArchiveDeniedAsync(anonymous, HttpMethod.Head, url, withRange: false);

            using (var allowedRequest = new HttpRequestMessage(HttpMethod.Get, url))
            {
                allowedRequest.Headers.Range = new RangeHeaderValue(0, 6);
                using var allowed = await _client.SendAsync(allowedRequest);
                allowed.StatusCode.Should().Be(HttpStatusCode.PartialContent);
                (await allowed.Content.ReadAsByteArrayAsync()).Should().Equal("PMTiles"u8.ToArray());
            }

            var serviceRestricted = _fixture.GetCurrentV2GraphSnapshot();
            SetGraph(initial.Graph with
            {
                Revision = serviceRestricted.Graph.Revision,
                Services = initial.Graph.Services.Select(service =>
                    service.Metadata.Id == source.Service.Metadata.Id
                        ? service with { AccessPolicy = restricted }
                        : service).ToArray()
            });

            await AssertArchiveDeniedAsync(anonymous, HttpMethod.Get, url, withRange: true);

            using (var allowedRequest = new HttpRequestMessage(HttpMethod.Get, url))
            {
                allowedRequest.Headers.Range = new RangeHeaderValue(0, 6);
                using var allowed = await _client.SendAsync(allowedRequest);
                allowed.StatusCode.Should().Be(HttpStatusCode.PartialContent);
            }

            var current = _fixture.GetCurrentV2GraphSnapshot();
            SetGraph(current.Graph with
            {
                Publications = current.Graph.Publications.Select(publication =>
                    publication.Metadata.Id == source.Publication.Metadata.Id
                        ? publication with
                        {
                            Status = publication.Status with { Lifecycle = MetadataV2LifecycleStatus.Retired }
                        }
                        : publication).ToArray()
            });

            using var retiredAdmin = await _client.GetAsync(url);
            retiredAdmin.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await retiredAdmin.Content.ReadAsByteArrayAsync()).Should().NotEqual("PMTiles"u8.ToArray());

            using var retiredAnonymous = await anonymous.GetAsync(url);
            retiredAnonymous.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            var latest = _fixture.GetCurrentV2GraphSnapshot();
            SetGraph(initial.Graph with { Revision = latest.Graph.Revision });
        }
    }

    [IntegrationTheory]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    [Endpoint("HEAD /api/v1/tiles/pmtiles/{*artifactId}")]
    [InlineData(ReadRestriction.RowFilter)]
    [InlineData(ReadRestriction.FieldMask)]
    public async Task PMTilesProxy_CallerReadPolicyRestrictsLayer_RefusesArchiveBytes(ReadRestriction restriction)
    {
        var artifactId = await PublishArchiveAsync();
        var url = $"/api/v1/tiles/pmtiles/{artifactId}";
        var resource = PMTilesProxySourceResolver.ResolveForPublish(
            _fixture.GetCurrentV2GraphSnapshot(), WebAppFixture.TestServiceId, WebAppFixture.TestLayerId)!.Resource;

        await using (await CallerReadPolicy.RestrictAsync(_fixture.Services, resource.Metadata.Name, restriction))
        {
            foreach (var request in ArtifactHttpAssertions.RestrictedReadRequests(url, rangeEnd: 6))
            {
                using var sent = request;
                using var response = await _client.SendAsync(sent);
                response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
                response.Headers.ETag.Should().BeNull();
                response.Content.Headers.ContentRange.Should().BeNull();
                (await response.Content.ReadAsByteArrayAsync()).Take(7).SequenceEqual("PMTiles"u8.ToArray())
                    .Should().BeFalse("a refused proxy response must not return archive bytes");
            }
        }

        using var unrestrictedRequest = new HttpRequestMessage(HttpMethod.Get, url);
        unrestrictedRequest.Headers.Range = new RangeHeaderValue(0, 6);
        using var unrestricted = await _client.SendAsync(unrestrictedRequest);
        unrestricted.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await unrestricted.Content.ReadAsByteArrayAsync()).Should().Equal("PMTiles"u8.ToArray());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PublishArchive_DefaultStrategy_ServesThroughRangeProxy()
    {
        var (status, json) = await WaitForJobCompletionAsync(await StartPublishJobAsync());
        using var result = json;
        status.Should().Be(OperationStatus.Completed);
        var descriptor = GetPropertyCaseInsensitive(result!.RootElement, "publishedArtifact");
        var artifactId = GetPropertyCaseInsensitive(descriptor, "artifactId").GetString();
        GetPropertyCaseInsensitive(descriptor, "urlStrategy").GetString().Should().Be(nameof(PMTilesUrlStrategy.RangeProxy));
        GetPropertyCaseInsensitive(descriptor, "accessUrl").GetString().Should().Be($"/api/v1/tiles/pmtiles/{artifactId}");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_LayerWithHiddenField_ServesArchiveBuiltWithoutIt()
    {
        var initial = _fixture.GetCurrentV2GraphSnapshot();
        var name = initial.Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId].SchemaFields.Single(field => field.Name == "name");
        try
        {
            _fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, name with { Hidden = true });
            var artifactId = await PublishArchiveAsync();
            (await RangeStatusAsync(artifactId)).Should().Be(HttpStatusCode.PartialContent);

            var archiveBytes = await _client.GetByteArrayAsync($"/api/v1/tiles/pmtiles/{artifactId}");
            var header = PMTilesHeader.ReadFrom(archiveBytes);
            var entries = ReadAllTileEntries(archiveBytes, header);
            entries.Should().NotBeEmpty("the published archive must contain at least one tile");

            var decodedFeatures = 0;
            var sawVisibleAttribute = false;
            foreach (var entry in entries)
            {
                var start = checked((int)(header.TileDataOffset + entry.Offset));
                var slice = archiveBytes[start..(start + checked((int)entry.Length))];
                var tileBytes = PMTilesDirectory.Decompress(slice, header.TileCompression);
                MvtTileDecoder.TryDecode(tileBytes, out var decoded).Should().BeTrue();
                foreach (var feature in decoded!.Layers.SelectMany(layer => layer.Features))
                {
                    decodedFeatures++;
                    feature.Attributes.Keys.Should().NotContain(
                        key => string.Equals(key, "name", StringComparison.OrdinalIgnoreCase),
                        "hidden field 'name' must not be emitted into PMTiles vector tiles");
                    feature.Attributes.Values.Should().NotContain(
                        value => value is string text && text.Contains("Feature", StringComparison.Ordinal),
                        "values from the hidden 'name' field must not leak into PMTiles vector tiles");
                    if (feature.Attributes.Keys.Any(key => string.Equals(key, "category", StringComparison.OrdinalIgnoreCase)))
                    {
                        sawVisibleAttribute = true;
                    }
                }
            }

            decodedFeatures.Should().BeGreaterThan(0, "the archive must contain decoded features to verify field omission");
            sawVisibleAttribute.Should().BeTrue("visible attributes must still be emitted when another field is hidden");
        }
        finally
        {
            RestoreGraph(initial);
        }
    }

    private static PMTilesEntry[] ReadAllTileEntries(byte[] archiveBytes, PMTilesHeader header)
    {
        var root = PMTilesDirectory.DeserializeEntries(PMTilesDirectory.Decompress(
            archiveBytes[checked((int)header.RootDirectoryOffset)..checked((int)(header.RootDirectoryOffset + header.RootDirectoryLength))],
            header.InternalCompression));
        var tiles = new List<PMTilesEntry>();
        foreach (var entry in root)
        {
            if (!entry.IsLeaf)
            {
                tiles.Add(entry);
                continue;
            }

            var leafStart = checked((int)(header.LeafDirectoryOffset + entry.Offset));
            tiles.AddRange(PMTilesDirectory.DeserializeEntries(PMTilesDirectory.Decompress(
                archiveBytes[leafStart..(leafStart + checked((int)entry.Length))],
                header.InternalCompression)));
        }

        return [.. tiles];
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    [Endpoint("GET /api/v1/tiles/pmtiles/{*artifactId}")]
    public async Task PMTilesProxy_PermanentFilterChangedAfterPublish_RefusesUntilRepublished()
    {
        var initial = _fixture.GetCurrentV2GraphSnapshot();
        try
        {
            var artifactId = await PublishArchiveAsync();
            _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId,
                permanentFilter: new MetadataV2PermanentFilter { Expression = "name <> 'archive-read-scope-test'" });
            (await RangeStatusAsync(artifactId)).Should().Be(HttpStatusCode.Forbidden);

            var republished = await PublishArchiveAsync();
            (await RangeStatusAsync(republished)).Should().Be(HttpStatusCode.PartialContent);
        }
        finally
        {
            RestoreGraph(initial);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    public async Task PublishBuildScope_PermanentFilterRelaxedAfterCapture_TileReadKeepsRecordedFilter()
    {
        var initial = _fixture.GetCurrentV2GraphSnapshot();
        using var scope = _fixture.Services.CreateScope();
        using var systemRead = JobSecurityScope.BeginSystem();
        var tiles = scope.ServiceProvider.GetRequiredService<ITileProvider>();
        try
        {
            _fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId,
                permanentFilter: new MetadataV2PermanentFilter { Expression = "name = 'archive-read-scope-no-feature'" });
            var resource = PMTilesProxySourceResolver.ResolveForPublish(
                _fixture.GetCurrentV2GraphSnapshot(), WebAppFixture.TestServiceId, WebAppFixture.TestLayerId)!.Resource;
            var buildScope = await ImmutableArchiveReadPolicy.CaptureBuildScopeAsync(scope.ServiceProvider, resource, CancellationToken.None);
            RestoreGraph(initial);

            var pinned = await tiles.GetMvtTileAsync(WebAppFixture.TestLayerId, 0, 0, 0, buildScope.Query, new TileOptions(), new LimitsOptions().Tiles);
            var unpinned = await tiles.GetMvtTileAsync(WebAppFixture.TestLayerId, 0, 0, 0, null, new TileOptions(), new LimitsOptions().Tiles);

            unpinned.Should().NotBeNullOrEmpty("the relaxed layer has features in the world tile");
            (pinned ?? []).Should().BeEmpty("a build read with the captured scope applies the filter recorded before the change");
        }
        finally
        {
            RestoreGraph(initial);
        }
    }

    private async Task<HttpStatusCode> RangeStatusAsync(string artifactId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/tiles/pmtiles/{artifactId}");
        request.Headers.Range = new RangeHeaderValue(0, 6);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    private void RestoreGraph(MetadataV2GraphSnapshot initial)
        => SetGraph(initial.Graph with { Revision = _fixture.GetCurrentV2GraphSnapshot().Graph.Revision });

    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/tile-operations/jobs")]
    [InlineData(ReadRestriction.RowFilter, PMTilesUrlStrategy.PublicUrl)]
    [InlineData(ReadRestriction.FieldMask, PMTilesUrlStrategy.PublicUrl)]
    [InlineData(ReadRestriction.FieldMask, PMTilesUrlStrategy.SignedUrl)]
    public async Task PublishArchive_ServerBypassingUrlForRestrictedLayer_FailsWithReason(
        ReadRestriction restriction, PMTilesUrlStrategy strategy)
    {
        var publish = _fixture.Services.GetRequiredService<IOptions<CloudStorageOptions>>().Value.PMTilesPublish;
        var configured = publish with { };
        var resource = PMTilesProxySourceResolver.ResolveForPublish(
            _fixture.GetCurrentV2GraphSnapshot(), WebAppFixture.TestServiceId, WebAppFixture.TestLayerId)!.Resource;
        publish.UrlStrategy = strategy;
        publish.PublicBucketBaseUrl = "https://cdn.example.test/tiles";
        try
        {
            await using (await CallerReadPolicy.RestrictAsync(_fixture.Services, resource.Metadata.Name, restriction))
            {
                var (status, json) = await WaitForJobCompletionAsync(await StartPublishJobAsync());
                using var result = json;
                status.Should().Be(OperationStatus.Failed);
                GetPropertyCaseInsensitive(result!.RootElement, "errorMessage").GetString()
                    .Should().Contain("bypass the server").And.Contain("RangeProxy");
            }
        }
        finally
        {
            publish.UrlStrategy = configured.UrlStrategy;
            publish.PublicBucketBaseUrl = configured.PublicBucketBaseUrl;
        }
    }

    private async Task AssertArchiveDeniedAsync(HttpClient client, HttpMethod method, string url, bool withRange)
    {
        using var request = new HttpRequestMessage(method, url);
        if (withRange)
        {
            request.Headers.Range = new RangeHeaderValue(0, 6);
        }

        request.Headers.TryAddWithoutValidation("If-None-Match", "*");
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.ETag.Should().BeNull();
        response.Headers.AcceptRanges.Should().NotContain("bytes");
        response.Content.Headers.ContentRange.Should().BeNull();
        if (method == HttpMethod.Get)
        {
            var body = await response.Content.ReadAsByteArrayAsync();
            body.Take(7).SequenceEqual("PMTiles"u8.ToArray()).Should().BeFalse(
                "a denied proxy response must not return the archive header");
        }
    }

    private void SetGraph(MetadataV2Graph graph)
        => _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { Revision = graph.Revision + 1 }, schema: _fixture.MetadataGraphSchema);

    private async Task<string> StartPublishJobAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/tile-operations/jobs", new
        {
            operation = "publish",
            serviceId = WebAppFixture.TestServiceId,
            layerId = WebAppFixture.TestLayerId,
            minZoom = 0,
            maxZoom = 1,
            maxTiles = 5
        });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return GetPropertyCaseInsensitive(json.RootElement, "jobId").GetString()!;
    }

    private async Task<(OperationStatus? Status, JsonDocument? Json)> WaitForJobCompletionAsync(string jobId, int timeoutSeconds = 30)
    {
        var timeout = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        JsonDocument? lastJson = null;

        while (DateTime.UtcNow < timeout)
        {
            var response = await _client.GetAsync($"/api/v1/admin/tile-operations/jobs/{jobId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            lastJson?.Dispose();
            lastJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var status = (OperationStatus)GetPropertyCaseInsensitive(lastJson.RootElement, "status").GetInt32();
            if (status is OperationStatus.Completed or OperationStatus.Failed)
            {
                return (status, lastJson);
            }

            await Task.Delay(200);
        }

        return (null, lastJson);
    }

    private static JsonElement GetPropertyCaseInsensitive(JsonElement element, string propertyName)
    {
        foreach (var property in element.EnumerateObject()
            .Where(property => string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)))
        {
            return property.Value;
        }

        throw new KeyNotFoundException($"Property '{propertyName}' was not found.");
    }
}

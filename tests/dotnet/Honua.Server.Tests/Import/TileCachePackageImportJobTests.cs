// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Import;

// A package above the in-request import size is accepted as a durable job: the request answers 202
// while the import is still running, and the job completes and serves the package afterwards.
[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class TileCachePackageImportJobTests : IAsyncLifetime
{
    private readonly DatabaseFixtureAdapter _database;
    private readonly TaskCompletionSource _importMayFinish = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebAppFixture _fixture;

    public TileCachePackageImportJobTests(DatabaseFixtureAdapter database)
    {
        _database = database;
        _fixture = new WebAppFixture().WithProductionJobSubstrate()
            .ConfigureServices(services =>
            {
                services.RemoveAll<ImportLimits>();
                services.AddSingleton(ImportLimits.Default with { BackgroundJobThresholdBytes = 1 });
                GateTileCacheWrites(services, _importMayFinish.Task);
            });
    }

    public async Task InitializeAsync()
    {
        await _database.DataSource.ClearJobSubstrateAsync();
        await _fixture.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await _database.DataSource.ClearJobSubstrateAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/tile-package")]
    [Endpoint("GET /api/v1/admin/operations/{operationId}")]
    [Endpoint("GET /tiles/imported/{tileCacheId}/{z}/{x}/{y}")]
    public async Task LargePackage_ImportOutlastingTheRequest_CompletesAsAJobAndIsServed()
    {
        var tileBytes = Encoding.ASCII.GetBytes("QUEUED-RASTER-TILE");
        var package = TileCachePackageEndpointTests.BuildCompactV2Package(tiles: [(2, 5, tileBytes)], level: 3);
        var path = $"/api/v1/admin/import/tile-package?tilesetId={Uri.EscapeDataString(await TileCachePackageEndpointTests.PublishedLayerResourceIdAsync(_fixture))}&fileName=queued.tpkx";
        var client = new ImportClient(_fixture.Client, Guid.NewGuid().ToString("N"));

        using var first = Raw(package);
        using var accepted = await client.PostAsync(path, first);
        var acceptedBody = await accepted.Content.ReadAsStringAsync();
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, acceptedBody);
        using var job = JsonDocument.Parse(acceptedBody);
        var statusUrl = job.RootElement.GetProperty("statusUrl").GetString()!;
        (await ReadStatusAsync(statusUrl)).Should().NotBe(OperationStatus.Completed, "the import is still held inside the job");

        _importMayFinish.SetResult();
        var tileCacheId = await WaitForCompletedTileCacheAsync(statusUrl);
        using var tile = await _fixture.Client.GetAsync($"/tiles/imported/{tileCacheId}/3/5/2");
        tile.StatusCode.Should().Be(HttpStatusCode.OK);
        (await tile.Content.ReadAsByteArrayAsync()).Should().Equal(tileBytes);

        using var second = Raw(package);
        using var retried = await client.PostAsync(path, second);
        retried.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await retried.Content.ReadAsStringAsync()).Should().Be(acceptedBody, "the same key and request return the same job");
    }

    private static ByteArrayContent Raw(byte[] package)
    {
        var content = new ByteArrayContent(package);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private async Task<OperationStatus> ReadStatusAsync(string statusUrl)
    {
        using var document = JsonDocument.Parse(await _fixture.Client.GetStringAsync(statusUrl));
        return ReadStatus(document.RootElement);
    }

    private async Task<string> WaitForCompletedTileCacheAsync(string statusUrl)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(90);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var document = JsonDocument.Parse(await _fixture.Client.GetStringAsync(statusUrl));
            var status = ReadStatus(document.RootElement);
            status.Should().NotBe(OperationStatus.Failed, document.RootElement.GetRawText());
            if (status == OperationStatus.Completed)
            {
                return Property(document.RootElement, "tileCacheId").GetString()!;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"The queued tile-cache package import at {statusUrl} did not complete.");
    }

    private static OperationStatus ReadStatus(JsonElement progress)
    {
        var status = Property(progress, "status");
        return status.ValueKind == JsonValueKind.Number
            ? (OperationStatus)status.GetInt32()
            : Enum.Parse<OperationStatus>(status.GetString()!, ignoreCase: true);
    }

    private static JsonElement Property(JsonElement element, string name)
        => element.EnumerateObject().First(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static void GateTileCacheWrites(IServiceCollection services, Task importMayFinish)
    {
        var registered = services.Last(descriptor => descriptor.ServiceType == typeof(IOgcTileCacheSink));
        services.Add(ServiceDescriptor.Scoped<IOgcTileCacheSink>(provider =>
            new GatedTileCacheSink((IOgcTileCacheSink)ActivatorUtilities.CreateInstance(provider, registered.ImplementationType!), importMayFinish)));
    }

    private sealed class GatedTileCacheSink(IOgcTileCacheSink inner, Task importMayFinish) : IOgcTileCacheSink
    {
        public async Task<string> EnsureTileCacheAsync(OgcTileCacheDescriptor descriptor, CancellationToken cancellationToken = default)
        {
            await importMayFinish.WaitAsync(cancellationToken);
            return await inner.EnsureTileCacheAsync(descriptor, cancellationToken);
        }

        public Task<OgcTileCacheWriteStatus> WriteTileAsync(OgcTileCacheRecord record, CancellationToken cancellationToken = default)
            => inner.WriteTileAsync(record, cancellationToken);

        public Task<OgcTileCacheWriteStatus> ReplaceTileAsync(OgcTileCacheRecord record, CancellationToken cancellationToken = default)
            => inner.ReplaceTileAsync(record, cancellationToken);

        public Task DeleteTilesExceptAsync(string tileCacheId, IReadOnlyList<OgcTileCoordinate> retained, CancellationToken cancellationToken = default)
            => inner.DeleteTilesExceptAsync(tileCacheId, retained, cancellationToken);
    }
}

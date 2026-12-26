// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed class GeoprocessingServiceSeederTests
{
    private static GeoprocessingServiceSeeder CreateSeeder(TestMetadataV2GraphProvider store)
        => new(store, NullLogger<GeoprocessingServiceSeeder>.Instance);

    [UnitTest]
    public async Task EnsureSeededAsync_OnBareGraph_AddsGpServerEnabledService()
    {
        var store = new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().Build());

        await CreateSeeder(store).EnsureSeededAsync();

        var services = (await store.GetCurrentAsync()).Graph.Services;
        var gp = services.Should()
            .ContainSingle(s => s.Metadata.Name == GeoprocessingServiceSeeder.ServiceName)
            .Which;
        gp.Metadata.Id.Should().Be(GeoprocessingServiceSeeder.ServiceId);
        gp.Status.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Active);
        MetadataV2ServiceProtocols.IsProtocolEnabled(gp, MetadataV2ServiceProtocols.GPServer)
            .Should().BeTrue();
        MetadataV2ServiceProtocols.IsProtocolEnabled(gp, MetadataV2ServiceProtocols.OgcApiProcesses)
            .Should().BeTrue();
    }

    [UnitTest]
    public async Task EnsureSeededAsync_WhenAServiceAlreadyExposesGpServer_IsNoOp()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .WithRevision(7)
            .AddService("svc-existing", "existing", protocols: [MetadataV2ServiceProtocols.GPServer])
            .Build();
        var store = new TestMetadataV2GraphProvider(graph);

        await CreateSeeder(store).EnsureSeededAsync();

        var current = (await store.GetCurrentAsync()).Graph;
        current.Services.Should().ContainSingle();
        current.Revision.Should().Be(7, "the seeder must not write when GPServer is already reachable");
    }

    [UnitTest]
    public async Task EnsureSeededAsync_PreservesExistingServices_WhenSeeding()
    {
        // A service that does NOT expose GPServer (only FeatureServer) must survive
        // the seed as a merge, not be replaced.
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-features", "features", protocols: [MetadataV2ServiceProtocols.FeatureServer])
            .Build();
        var store = new TestMetadataV2GraphProvider(graph);

        await CreateSeeder(store).EnsureSeededAsync();

        var services = (await store.GetCurrentAsync()).Graph.Services;
        services.Should().Contain(s => s.Metadata.Name == "features");
        services.Should().Contain(s =>
            s.Metadata.Name == GeoprocessingServiceSeeder.ServiceName &&
            MetadataV2ServiceProtocols.IsProtocolEnabled(s, MetadataV2ServiceProtocols.GPServer));
    }

    [UnitTest]
    public async Task EnsureSeededAsync_IsIdempotent_AcrossRepeatedRuns()
    {
        var store = new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().Build());
        var seeder = CreateSeeder(store);

        await seeder.EnsureSeededAsync();
        await seeder.EnsureSeededAsync();

        (await store.GetCurrentAsync()).Graph.Services
            .Count(s => s.Metadata.Name == GeoprocessingServiceSeeder.ServiceName)
            .Should().Be(1, "the second run must be a no-op since GPServer is now reachable");
    }

    [UnitTest]
    public async Task EnsureSeededAsync_WhenMetadataIsLoadedConcurrentlyBySql_DoesNotOverwriteIt()
    {
        var initial = new TestMetadataV2GraphBuilder().WithRevision(1).Build();
        var sqlLoaded = new TestMetadataV2GraphBuilder()
            .WithRevision(1)
            .AddService("svc-sql", "sdk_conformance", protocols: [MetadataV2ServiceProtocols.FeatureServer])
            .AddResource("res-layer-1", "points")
            .AddPublication("pub-1", "svc-sql", "res-layer-1", layerIndex: 1)
            .Build();
        var store = new ConcurrentWriteGraphStore(
            new MetadataV2GraphSnapshot(initial, "\"empty\"", DateTimeOffset.UtcNow),
            new MetadataV2GraphSnapshot(sqlLoaded, "\"sql-etag\"", DateTimeOffset.UtcNow));
        var seeder = new GeoprocessingServiceSeeder(store, NullLogger<GeoprocessingServiceSeeder>.Instance);

        await seeder.EnsureSeededAsync();

        store.ObservedExpectedEtag.Should().Be("\"empty\"");
        (await store.GetCurrentAsync()).Graph.Services.Select(s => s.Metadata.Name)
            .Should().Equal("sdk_conformance");
        (await store.GetCurrentAsync()).Graph.Publications.Select(p => p.Metadata.Id)
            .Should().Equal("pub-1");
    }

    private sealed class ConcurrentWriteGraphStore(
        MetadataV2GraphSnapshot initialSnapshot,
        MetadataV2GraphSnapshot concurrentSnapshot) : IMetadataV2GraphStore
    {
        private MetadataV2GraphSnapshot _current = initialSnapshot;
        private bool _injected;

        public string? ObservedExpectedEtag { get; private set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            var result = _current;
            if (!_injected)
            {
                _injected = true;
                _current = concurrentSnapshot;
            }

            return ValueTask.FromResult(result);
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(_current.Revision == revision ? _current : null);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
        {
            ObservedExpectedEtag = expectedEtag;
            if (expectedEtag is not null && !string.Equals(expectedEtag, _current.Etag, StringComparison.Ordinal))
            {
                throw new MetadataV2GraphConcurrencyException("concurrent SQL write", expectedEtag, _current.Etag);
            }

            _current = new MetadataV2GraphSnapshot(graph, $"\"saved-{graph.Revision}\"", DateTimeOffset.UtcNow);
            return Task.FromResult(_current);
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}

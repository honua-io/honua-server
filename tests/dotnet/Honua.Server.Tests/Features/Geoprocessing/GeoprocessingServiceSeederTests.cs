// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
        var store = new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().WithRevision(0).Build());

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
    public async Task EnsureSeededAsync_OnPopulatedGraphWithoutGpProtocols_DoesNotReseedAnonymousService()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-features", "features", protocols: [MetadataV2ServiceProtocols.FeatureServer])
            .Build();
        var store = new TestMetadataV2GraphProvider(graph);

        await CreateSeeder(store).EnsureSeededAsync();

        var services = (await store.GetCurrentAsync()).Graph.Services;
        services.Should().ContainSingle(s => s.Metadata.Name == "features");
        services.Should().NotContain(s => s.Metadata.Name == GeoprocessingServiceSeeder.ServiceName);
    }

    [UnitTest]
    public async Task EnsureSeededAsync_WhenGraphStoreThrowsInvalidOperationException_PropagatesWithoutSaving()
    {
        var store = new ThrowingGraphStore(new InvalidOperationException("schema floor not reached"));
        var seeder = new GeoprocessingServiceSeeder(store, NullLogger<GeoprocessingServiceSeeder>.Instance);

        Func<Task> act = () => seeder.EnsureSeededAsync();

        await act.Should().ThrowAsync<InvalidOperationException>();
        store.SaveCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task SeedHostedService_WhenInitialSeedFailsTransiently_RetriesAndSeedsDefaultService()
    {
        var inner = new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().WithRevision(0).Build());
        var transientStore = new TransientFailureGraphStore(inner, failuresBeforeSuccess: 1);
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IMetadataV2GraphStore>(transientStore);
        services.AddScoped<GeoprocessingServiceSeeder>();
        await using var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder().Build();
        var hostedService = new GeoprocessingSeedHostedService(
            provider,
            configuration,
            NullLogger<GeoprocessingSeedHostedService>.Instance);

        await hostedService.StartAsync(CancellationToken.None);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && transientStore.ReadAttempts < 2)
        {
            await Task.Delay(50);
        }

        await hostedService.StopAsync(CancellationToken.None);

        transientStore.ReadAttempts.Should().BeGreaterThanOrEqualTo(2);
        (await inner.GetCurrentAsync()).Graph.Services
            .Should().ContainSingle(s => s.Metadata.Name == GeoprocessingServiceSeeder.ServiceName);
    }

    [UnitTest]
    public async Task EnsureSeededAsync_OnEmptyGraphAtRevisionOne_DoesNotSeedAnonymousService()
    {
        var graph = new TestMetadataV2GraphBuilder().WithRevision(1).Build();
        var store = new TestMetadataV2GraphProvider(graph);

        await CreateSeeder(store).EnsureSeededAsync();

        var current = (await store.GetCurrentAsync()).Graph;
        current.Services.Should().BeEmpty();
        current.Revision.Should().Be(1);
    }

    [UnitTest]
    public async Task EnsureSeededAsync_OnEmptyGraphAfterDeletionRevision_DoesNotReviveDeletedService()
    {
        var graph = new TestMetadataV2GraphBuilder().WithRevision(2).Build();
        var store = new TestMetadataV2GraphProvider(graph);

        await CreateSeeder(store).EnsureSeededAsync();

        var current = (await store.GetCurrentAsync()).Graph;
        current.Services.Should().BeEmpty();
        current.Revision.Should().Be(2);
    }

    [UnitTest]
    public async Task AddGeoprocessingDefaultServiceSeeding_RegistersDeferredRecoveryCheckThatSeedsAfterTransientFailure()
    {
        var inner = new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().WithRevision(0).Build());
        var transientStore = new TransientFailureGraphStore(inner, failuresBeforeSuccess: 1);
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IMetadataV2GraphStore>(transientStore);
        services.AddGeoprocessingDefaultServiceSeeding(configuration);
        await using var provider = services.BuildServiceProvider();

        var hostedService = provider.GetRequiredService<GeoprocessingSeedHostedService>();
        await hostedService.StartAsync(CancellationToken.None);
        await hostedService.StopAsync(CancellationToken.None);

        var recoveryChecks = provider.GetServices<DeferredDatabaseRecoveryCheck>().ToArray();
        recoveryChecks.Should().ContainSingle();
        await recoveryChecks[0].ValidateAsync(CancellationToken.None);

        (await inner.GetCurrentAsync()).Graph.Services
            .Should().ContainSingle(s => s.Metadata.Name == GeoprocessingServiceSeeder.ServiceName);
    }

    [UnitTest]
    public async Task EnsureSeededAsync_IsIdempotent_AcrossRepeatedRuns()
    {
        var store = new TestMetadataV2GraphProvider(new TestMetadataV2GraphBuilder().WithRevision(0).Build());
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
        var initial = new TestMetadataV2GraphBuilder().WithRevision(0).Build();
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

    private sealed class ThrowingGraphStore(Exception error) : IMetadataV2GraphStore
    {
        public int SaveCalls { get; private set; }

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<MetadataV2GraphSnapshot>(error);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            return Task.FromResult(new MetadataV2GraphSnapshot(graph, "\"saved\"", DateTimeOffset.UtcNow));
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class TransientFailureGraphStore(
        IMetadataV2GraphStore inner,
        int failuresBeforeSuccess) : IMetadataV2GraphStore
    {
        private int _reads;

        public int ReadAttempts => Volatile.Read(ref _reads);

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            var attempt = Interlocked.Increment(ref _reads);
            if (attempt <= failuresBeforeSuccess)
            {
                return ValueTask.FromException<MetadataV2GraphSnapshot>(
                    new TimeoutException("transient database outage"));
            }

            return inner.GetCurrentAsync(cancellationToken);
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => inner.GetByRevisionAsync(revision, cancellationToken);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
            => inner.SaveAsync(graph, expectedEtag, cancellationToken);

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => inner.ActivateRevisionAsync(revision, expectedCurrentEtag, cancellationToken);
    }
}

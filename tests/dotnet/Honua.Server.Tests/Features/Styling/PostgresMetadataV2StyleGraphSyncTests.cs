// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Db.Postgres.Features.Metadata;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Styling;

public sealed class PostgresMetadataV2StyleGraphSyncTests
{
    [UnitTest]
    public async Task SyncLayerStylesAsync_RetriesOnConcurrencyConflict_AndPreservesConcurrentWrite()
    {
        var graphStore = new ConflictingGraphStore(
            BuildSnapshot(etag: "etag-1", revision: 1, title: "Initial"),
            BuildSnapshot(etag: "etag-2", revision: 2, title: "Concurrent Write"));
        var styleCatalog = CreateStyleCatalog();
        var sync = new PostgresMetadataV2StyleGraphSync(
            graphStore,
            styleCatalog,
            NullLogger<PostgresMetadataV2StyleGraphSync>.Instance);

        await sync.SyncLayerStylesAsync(7);

        graphStore.Saved.Should().ContainSingle();
        var (savedEtag, savedGraph) = graphStore.Saved[0];
        savedEtag.Should().Be("etag-2");
        savedGraph.Resources.Should().Contain(r => r.Metadata.Id == "res-7" && r.Metadata.Title == "Concurrent Write");
        savedGraph.Resources.Should().Contain(r => r.Type == MetadataV2ObjectType.Style && r.Metadata.Title == "Style 7");
    }

    private sealed class ConflictingGraphStore(params MetadataV2GraphSnapshot[] snapshots) : IMetadataV2GraphStore
    {
        private int _readIndex;

        public List<(string? ExpectedEtag, MetadataV2Graph Graph)> Saved { get; } = [];

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
        {
            var index = Math.Min(_readIndex++, snapshots.Length - 1);
            return ValueTask.FromResult(snapshots[index]);
        }

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph,
            string? expectedEtag,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(expectedEtag, "etag-1", StringComparison.Ordinal))
            {
                return Task.FromException<MetadataV2GraphSnapshot>(
                    new MetadataV2GraphConcurrencyException("conflict", "etag-1", "etag-2"));
            }

            Saved.Add((expectedEtag, graph));
            return Task.FromResult(new MetadataV2GraphSnapshot(graph, "etag-3", DateTimeOffset.UtcNow));
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision,
            string? expectedCurrentEtag,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static IStyleCatalog CreateStyleCatalog()
    {
        var styleCatalog = Substitute.For<IStyleCatalog>();
        styleCatalog.GetStylesForLayerAsync(7, Arg.Any<CancellationToken>())
            .Returns(
            [
                new StyleCatalogRecord
                {
                    StyleId = "style-layer-7",
                    MapLibreStyleJson = """{"version":8,"sources":{},"layers":[]}""",
                    Title = "Style 7",
                    StyleVersion = 1,
                    CreatedAt = DateTimeOffset.UnixEpoch,
                    UpdatedAt = DateTimeOffset.UnixEpoch,
                },
            ]);
        return styleCatalog;
    }

    private static MetadataV2GraphSnapshot BuildSnapshot(string etag, long revision, string title)
    {
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddResource("res-7", "parcels", MetadataV2ObjectType.Table)
            .AddStorageBinding("bind-7", "res-7", "public.parcels", storageLayerId: 7)
            .Build();
        var updatedResources = baseGraph.Resources
            .Select(r => r.Metadata.Id == "res-7" ? r with { Metadata = r.Metadata with { Title = title } } : r)
            .ToArray();
        var graph = baseGraph with { Revision = revision, Resources = updatedResources };
        return new MetadataV2GraphSnapshot(graph, etag, DateTimeOffset.UtcNow);
    }
}

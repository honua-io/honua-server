// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

// Stands in for the Postgres history trigger on the in-memory graph: records resource and service
// metadata edits with the actor the request-scoped provider reports at save time, and serves them back filtered.
internal sealed class RecordingMetadataHistoryStore(
    TestMetadataV2GraphProvider inner,
    IMetadataActorProvider actorProvider) : IMetadataV2GraphStore, IMetadataFieldHistoryStore
{
    private readonly record struct HistoryDiffContext
    {
        public required string ItemKind { get; init; }
        public required string ItemId { get; init; }
        public required long Revision { get; init; }
        public required string Actor { get; init; }
    }

    private readonly record struct FieldChange(string[] FieldPath, string? OldValue, string? NewValue);

    private readonly ConcurrentQueue<MetadataFieldHistoryEntry> _entries = new();

    public static WebAppFixture CreateHistoryFixture() => new WebAppFixture().UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder => builder.UseEnvironment("Test")
            .UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword))
        .ConfigureServices(services =>
        {
            services.RemoveAll<IMetadataV2GraphStore>();
            services.RemoveAll<IMetadataFieldHistoryStore>();
            services.AddSingleton(sp => new RecordingMetadataHistoryStore(
                sp.GetRequiredService<TestMetadataV2GraphProvider>(),
                sp.GetRequiredService<IMetadataActorProvider>()));
            services.AddSingleton<IMetadataV2GraphStore>(sp => sp.GetRequiredService<RecordingMetadataHistoryStore>());
            services.AddSingleton<IMetadataFieldHistoryStore>(sp => sp.GetRequiredService<RecordingMetadataHistoryStore>());
        });

    public ConcurrentQueue<MetadataFieldHistoryQuery> Queries { get; } = new();

    public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default) =>
        inner.GetCurrentAsync(cancellationToken);

    public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default) =>
        inner.GetByRevisionAsync(revision, cancellationToken);

    public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(long revision, string? expectedCurrentEtag, CancellationToken cancellationToken = default) =>
        inner.ActivateRevisionAsync(revision, expectedCurrentEtag, cancellationToken);

    public async Task<MetadataV2GraphSnapshot> SaveAsync(MetadataV2Graph graph, string? expectedEtag, CancellationToken cancellationToken = default)
    {
        var before = await inner.GetCurrentAsync(cancellationToken);
        var saved = await inner.SaveAsync(graph, expectedEtag, cancellationToken);
        var actor = actorProvider.GetCurrentActor() ?? "system:metadata-publisher";
        foreach (var resource in saved.Graph.Resources)
        {
            var previous = before.Graph.Resources.FirstOrDefault(r => r.Metadata.Id == resource.Metadata.Id);
            if (previous is not null)
            {
                var ctx = new HistoryDiffContext { ItemKind = "resources", ItemId = resource.Metadata.Id, Revision = saved.Graph.Revision, Actor = actor };
                RecordDiffs(ctx, previous.Metadata, resource.Metadata);
            }
        }
        foreach (var service in saved.Graph.Services)
        {
            var previous = before.Graph.Services.FirstOrDefault(s => s.Metadata.Id == service.Metadata.Id);
            if (previous is not null)
            {
                var ctx = new HistoryDiffContext { ItemKind = "services", ItemId = service.Metadata.Id, Revision = saved.Graph.Revision, Actor = actor };
                RecordDiffs(ctx, previous.Metadata, service.Metadata);
            }
        }
        return saved;
    }

    private void RecordDiffs(HistoryDiffContext context, MetadataV2ObjectMetadata previous, MetadataV2ObjectMetadata current)
    {
        RecordField(context, new(["title"], previous.Title, current.Title));
        RecordField(context, new(["license"], previous.License, current.License));
        RecordField(context, new(["attribution"], previous.Attribution, current.Attribution));
        RecordField(context, new(["publisher"], previous.Publisher, current.Publisher));
        RecordField(context, new(["fees"], previous.Fees, current.Fees));
        RecordField(context, new(["accessConstraints"], previous.AccessConstraints, current.AccessConstraints));
        RecordField(context, new(["contactPoint", "email"], previous.ContactPoint?.Email, current.ContactPoint?.Email));
    }

    private void RecordField(HistoryDiffContext context, FieldChange change)
    {
        if (change.OldValue == change.NewValue)
            return;
        _entries.Enqueue(new MetadataFieldHistoryEntry
        {
            Id = _entries.Count + 1,
            Revision = context.Revision,
            ItemKind = context.ItemKind,
            ItemId = context.ItemId,
            FieldPath = change.FieldPath,
            OldValue = JsonSerializer.SerializeToElement(change.OldValue),
            NewValue = JsonSerializer.SerializeToElement(change.NewValue),
            Actor = context.Actor,
        });
    }

    public Task<MetadataFieldHistoryPage> ListAsync(MetadataFieldHistoryQuery query, CancellationToken cancellationToken = default)
    {
        Queries.Enqueue(query);
        var items = _entries
            .Where(entry => query.ItemId is null || entry.ItemId == query.ItemId)
            .Where(entry => query.FieldPrefix is null || string.Join('.', entry.FieldPath).StartsWith(query.FieldPrefix, StringComparison.Ordinal))
            .Reverse()
            .Take(query.Limit)
            .ToArray();
        return Task.FromResult(new MetadataFieldHistoryPage { Items = items, HasMore = false });
    }
}

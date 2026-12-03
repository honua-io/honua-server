// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Admin;

// Stands in for the Postgres history trigger on the in-memory graph: records resource title edits
// with the actor the request-scoped provider reports at save time, and serves them back filtered.
internal sealed class RecordingMetadataHistoryStore(
    TestMetadataV2GraphProvider inner,
    IMetadataActorProvider actorProvider) : IMetadataV2GraphStore, IMetadataFieldHistoryStore
{
    private readonly ConcurrentQueue<MetadataFieldHistoryEntry> _entries = new();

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
                RecordDiffs("resources", resource.Metadata.Id, saved.Graph.Revision, previous.Metadata, resource.Metadata, actor);
        }
        foreach (var service in saved.Graph.Services)
        {
            var previous = before.Graph.Services.FirstOrDefault(s => s.Metadata.Id == service.Metadata.Id);
            if (previous is not null)
                RecordDiffs("services", service.Metadata.Id, saved.Graph.Revision, previous.Metadata, service.Metadata, actor);
        }
        return saved;
    }

    private void RecordDiffs(
        string itemKind,
        string itemId,
        long revision,
        MetadataV2ObjectMetadata previous,
        MetadataV2ObjectMetadata current,
        string actor)
    {
        RecordField(itemKind, itemId, revision, ["title"], previous.Title, current.Title, actor);
        RecordField(itemKind, itemId, revision, ["license"], previous.License, current.License, actor);
        RecordField(itemKind, itemId, revision, ["attribution"], previous.Attribution, current.Attribution, actor);
        RecordField(itemKind, itemId, revision, ["publisher"], previous.Publisher, current.Publisher, actor);
        RecordField(itemKind, itemId, revision, ["fees"], previous.Fees, current.Fees, actor);
        RecordField(itemKind, itemId, revision, ["accessConstraints"], previous.AccessConstraints, current.AccessConstraints, actor);
        RecordField(itemKind, itemId, revision, ["contactPoint", "email"], previous.ContactPoint?.Email, current.ContactPoint?.Email, actor);
    }

    private void RecordField(
        string itemKind,
        string itemId,
        long revision,
        string[] fieldPath,
        string? oldValue,
        string? newValue,
        string actor)
    {
        if (oldValue == newValue)
            return;
        _entries.Enqueue(new MetadataFieldHistoryEntry
        {
            Id = _entries.Count + 1,
            Revision = revision,
            ItemKind = itemKind,
            ItemId = itemId,
            FieldPath = fieldPath,
            OldValue = JsonSerializer.SerializeToElement(oldValue),
            NewValue = JsonSerializer.SerializeToElement(newValue),
            Actor = actor,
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

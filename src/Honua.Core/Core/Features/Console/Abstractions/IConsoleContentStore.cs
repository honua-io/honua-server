// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Domain;

namespace Honua.Core.Features.Console.Abstractions;

public interface IConsoleContentStore
{
    Task<ConsoleContentListResult> ListAsync(ConsoleContentQuery query, CancellationToken cancellationToken = default);

    Task<ConsoleContentItem?> GetAsync(string id, CancellationToken cancellationToken = default);

    Task<ConsoleContentItem> CreateAsync(ConsoleContentItem item, CancellationToken cancellationToken = default);

    // A supplied generation must match the stored one exactly; a null generation is last-write-wins.
    Task<ConsoleContentItem?> UpdateAsync(ConsoleContentItem item, CancellationToken cancellationToken = default);

    // A patch that would leave team visibility without a team scope, that was authorized for an item kept personal
    // by one owner and has since changed, or that names a generation other than the stored one, is rejected inside the write:
    // the patch cannot set the scope, and the item may change after it was read. A patch advances the generation.
    Task<ConsoleContentItem?> PatchAsync(string id, ConsoleContentItemPatch patch, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);

    // Deletes the item only while it still holds the expected generation, checked inside the delete.
    Task<bool> DeleteAsync(string id, long expectedGeneration, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConsoleContentItem>> GetProvenanceChainAsync(string id, int maxDepth, CancellationToken cancellationToken = default);
}

public sealed record ConsoleContentItemPatch
{
    public string? Title { get; init; }

    public string? Description { get; init; }

    public IReadOnlyList<string>? Tags { get; init; }

    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    public ConsoleVisibility? Visibility { get; init; }

    public string? UpdatedById { get; init; }

    public string? PersonalOwnerId { get; init; }

    public long? ExpectedGeneration { get; init; }

    public void EnsureStillPersonal(ConsoleContentItem stored)
    {
        if (PersonalOwnerId is { } owner && !stored.IsPersonalTo(owner))
            throw new InvalidOperationException("Console content item changed after this edit was authorized; refresh and retry.");
    }

    public void EnsureGeneration(ConsoleContentItem stored)
    {
        if (ExpectedGeneration is { } expected)
            ConsoleContentStaleGenerationException.ThrowIfStale(stored, expected);
    }
}

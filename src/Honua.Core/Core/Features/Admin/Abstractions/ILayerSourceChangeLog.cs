// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Abstractions;

// Remembers that a source-backed layer's table stopped matching its publication, so an administrator sees it
// after the failing read. The first record stands until a successful refresh clears it.
public interface ILayerSourceChangeLog
{
    Task RecordAsync(LayerSourceChange change, CancellationToken cancellationToken);

    Task<LayerSourceChange?> FindAsync(int storageLayerId, CancellationToken cancellationToken);

    async Task<IReadOnlyList<LayerSourceChange>> ListAsync(
        IReadOnlyCollection<int> storageLayerIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(storageLayerIds);
        var results = new List<LayerSourceChange>();
        foreach (var storageLayerId in storageLayerIds)
        {
            if (await FindAsync(storageLayerId, cancellationToken).ConfigureAwait(false) is { } change)
            {
                results.Add(change);
            }
        }

        return results;
    }

    Task ClearAsync(int storageLayerId, CancellationToken cancellationToken);
}

// Columns lists the published columns found missing or retyped; SourceMissing means the table itself is gone.
public sealed record LayerSourceChange(int StorageLayerId, IReadOnlyList<string> Columns)
{
    public bool SourceMissing { get; init; }

    public DateTimeOffset DetectedAt { get; init; }
}

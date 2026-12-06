// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Studio.Abstractions;

// Finds Studio items whose draft, saved or published content still names a published source.
public interface IStudioSourceReferenceIndex
{
    Task<IReadOnlyList<StudioSourceReferenceRow>> FindReferencingItemsAsync(
        StudioSourceReferenceQuery query,
        CancellationToken cancellationToken = default);
}

public sealed record StudioSourceLocator(string ServiceId, int LayerIndex);

// A content member references a source by sourceId or ref equal to one of SourceIds, or by a
// locator whose serviceId and layerId equal one of Locators.
public sealed record StudioSourceReferenceQuery
{
    public required IReadOnlySet<string> SourceIds { get; init; }

    public required IReadOnlyList<StudioSourceLocator> Locators { get; init; }

    public bool IsEmpty => SourceIds.Count == 0 && Locators.Count == 0;
}

public sealed record StudioSourceReferenceRow
{
    public required string ItemId { get; init; }

    public required string Family { get; init; }

    public required string PackageKey { get; init; }
}

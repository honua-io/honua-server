// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Metadata.Domain;

public enum PublicCatalogAccessMode
{
    Open,
    ClosedForAnonymous,
}

public enum PublicCatalogSortOrder
{
    TitleAsc,
    TitleDesc,
    UpdatedDesc,
    CreatedDesc,
}

public static class PublicCatalogItemKinds
{
    public const string Service = "service";
    public const string Layer = "layer";
    public const string Folder = "folder";
}

public static class PublicCatalogLimits
{
    public const int DefaultLimit = 25;
    public const int MaxLimit = 50;
    public const int MaxTextLength = 200;
    public const int MaxFacetValuesPerFilter = 20;
    public const int MaxOffset = 10_000;
}

public sealed record PublicCatalogBbox
{
    public double MinX { get; init; }

    public double MinY { get; init; }

    public double MaxX { get; init; }

    public double MaxY { get; init; }

    public bool Intersects(PublicCatalogBbox other)
        => MinX <= other.MaxX && MaxX >= other.MinX && MinY <= other.MaxY && MaxY >= other.MinY;
}

public sealed record PublicCatalogTemporalRange(DateTimeOffset? Start, DateTimeOffset? End)
{
    public bool Intersects(PublicCatalogTemporalRange other)
    {
        var startA = Start ?? DateTimeOffset.MinValue;
        var endA = End ?? DateTimeOffset.MaxValue;
        var startB = other.Start ?? DateTimeOffset.MinValue;
        var endB = other.End ?? DateTimeOffset.MaxValue;
        return startA <= endB && endA >= startB;
    }
}

public sealed record PublicCatalogCursor(int Offset);

public sealed record PublicCatalogCursorParseResult
{
    public PublicCatalogCursor? Cursor { get; init; }

    public string? Error { get; init; }

    public bool IsValid => Error is null;

    public static PublicCatalogCursorParseResult Ok(PublicCatalogCursor? cursor) => new() { Cursor = cursor };

    public static PublicCatalogCursorParseResult Fail(string error) => new() { Error = error };
}

public sealed record PublicCatalogQuery
{
    public string? Text { get; init; }

    public IReadOnlyList<string> Types { get; init; } = [];

    public IReadOnlyList<string> Protocols { get; init; } = [];

    public IReadOnlyList<string> Folders { get; init; } = [];

    public IReadOnlyList<string> Tags { get; init; } = [];

    public IReadOnlyList<string> Owners { get; init; } = [];

    public PublicCatalogBbox? Bbox { get; init; }

    public PublicCatalogTemporalRange? Datetime { get; init; }

    public PublicCatalogSortOrder Sort { get; init; } = PublicCatalogSortOrder.TitleAsc;

    public int Limit { get; init; } = PublicCatalogLimits.DefaultLimit;

    public PublicCatalogCursor? Cursor { get; init; }
}

public sealed record PublicCatalogParseResult
{
    public PublicCatalogQuery? Query { get; init; }

    public string? Error { get; init; }

    public bool IsSuccess => Query is not null && Error is null;

    public static PublicCatalogParseResult Ok(PublicCatalogQuery query) => new() { Query = query };

    public static PublicCatalogParseResult Fail(string error) => new() { Error = error };
}

public sealed record PublicCatalogSearchRequest
{
    public required MetadataV2GraphSnapshot Snapshot { get; init; }

    public required ClaimsPrincipal Principal { get; init; }

    public required string BaseUrl { get; init; }

    public required PublicCatalogQuery Query { get; init; }

    public string? TenantId { get; init; }

    public IReadOnlySet<string>? EnabledServerProtocols { get; init; }

    public PublicCatalogAccessMode AccessMode { get; init; } = PublicCatalogAccessMode.Open;
}

public sealed record PublicCatalogServiceDetailRequest
{
    public required MetadataV2GraphSnapshot Snapshot { get; init; }

    public required ClaimsPrincipal Principal { get; init; }

    public required string BaseUrl { get; init; }

    public required string ServiceId { get; init; }

    public string? TenantId { get; init; }

    public IReadOnlySet<string>? EnabledServerProtocols { get; init; }

    public PublicCatalogAccessMode AccessMode { get; init; } = PublicCatalogAccessMode.Open;
}

public sealed record PublicCatalogProtocolLink
{
    public required string Protocol { get; init; }

    public required string Rel { get; init; }

    public required string Href { get; init; }

    public required string Title { get; init; }

    public required string MediaType { get; init; }
}

public sealed record PublicCatalogLayerSummary
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public int? LayerIndex { get; init; }

    public string? GeometryType { get; init; }

    public required string Access { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public PublicCatalogBbox? Extent { get; init; }

    public PublicCatalogTemporalRange? TemporalExtent { get; init; }

    public IReadOnlyList<string> Protocols { get; init; } = [];

    public IReadOnlyList<PublicCatalogProtocolLink> ProtocolLinks { get; init; } = [];
}

public sealed record PublicCatalogItem
{
    public required string Id { get; init; }

    public required string Kind { get; init; }

    public required string Name { get; init; }

    public string? PublicName { get; init; }

    public required string Title { get; init; }

    public string? Description { get; init; }

    public required string Owner { get; init; }

    public required string Access { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }

    public string? FolderId { get; init; }

    public string? FolderPath { get; init; }

    public string? ServiceId { get; init; }

    public int? LayerIndex { get; init; }

    public string? GeometryType { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];

    public PublicCatalogBbox? Extent { get; init; }

    public PublicCatalogTemporalRange? TemporalExtent { get; init; }

    public IReadOnlyList<string> Protocols { get; init; } = [];

    public IReadOnlyList<PublicCatalogProtocolLink> ProtocolLinks { get; init; } = [];

    public IReadOnlyList<PublicCatalogLayerSummary>? Layers { get; init; }

    public int? ServiceCount { get; init; }
}

public sealed record PublicCatalogFacetBucket(string Value, int Count);

public sealed record PublicCatalogFacets
{
    public IReadOnlyList<PublicCatalogFacetBucket> Types { get; init; } = [];

    public IReadOnlyList<PublicCatalogFacetBucket> Protocols { get; init; } = [];

    public IReadOnlyList<PublicCatalogFacetBucket> Folders { get; init; } = [];

    public IReadOnlyList<PublicCatalogFacetBucket> Tags { get; init; } = [];

    public IReadOnlyList<PublicCatalogFacetBucket> Owners { get; init; } = [];

    public static PublicCatalogFacets Empty { get; } = new();
}

public sealed record PublicCatalogSearchResponse
{
    public bool IsCatalogClosed { get; init; }

    public IReadOnlyList<PublicCatalogItem> Items { get; init; } = [];

    public int TotalMatched { get; init; }

    public int Limit { get; init; }

    public string? NextCursor { get; init; }

    public PublicCatalogFacets Facets { get; init; } = PublicCatalogFacets.Empty;
}

public sealed record PublicCatalogServiceDetailResponse
{
    public bool IsCatalogClosed { get; init; }

    public PublicCatalogItem? Service { get; init; }
}

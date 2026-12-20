// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Admin;

[Flags]
internal enum CatalogSearchGroups
{
    None = 0,
    Folders = 1,
    Services = 2,
    Layers = 4,
    Styles = 8,
    All = Folders | Services | Layers | Styles,
}

internal sealed record CatalogSearchQuery
{
    public string? Text { get; init; }

    public string FolderId { get; init; } = string.Empty;

    public string? Environment { get; init; }

    public CatalogSearchGroups Groups { get; init; } = CatalogSearchGroups.All;

    public int Limit { get; init; } = CatalogSearchLimits.DefaultLimit;

    public int Offset { get; init; }
}

internal static class CatalogSearchLimits
{
    internal const int DefaultLimit = 25;

    internal const int MaxLimit = 100;

    internal const int MaxOffset = 10_000;
}

internal sealed record CatalogSearchScope
{
    public string? TenantId { get; init; }
}

internal sealed record CatalogSearchResponse
{
    public string? Query { get; init; }

    public string? FolderId { get; init; }

    public string? Environment { get; init; }

    public required int Limit { get; init; }

    public string? NextCursor { get; init; }

    public required int TotalCount { get; init; }

    public required CatalogSearchGroup<CatalogFolderSearchItem> Folders { get; init; }

    public required CatalogSearchGroup<CatalogServiceSearchItem> Services { get; init; }

    public required CatalogSearchGroup<CatalogLayerSearchItem> Layers { get; init; }

    public required CatalogSearchGroup<CatalogStyleSearchItem> Styles { get; init; }
}

internal sealed record CatalogSearchGroup<TItem>
{
    public required IReadOnlyList<TItem> Items { get; init; }

    public required int Total { get; init; }

    public required bool HasMore { get; init; }

    public bool Truncated { get; init; }

    public string? NextCursor { get; init; }
}

internal sealed record CatalogFolderSearchItem
{
    public string Kind { get; init; } = "folder";

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Title { get; init; }

    public required string Target { get; init; }
}

internal sealed record CatalogServiceSearchItem
{
    public string Kind { get; init; } = "service";

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? PublicName { get; init; }

    public string? Title { get; init; }

    public string? FolderId { get; init; }

    public string? FolderName { get; init; }

    public required IReadOnlyList<string> Protocols { get; init; }

    public required string Target { get; init; }
}

internal sealed record CatalogLayerSearchItem
{
    public string Kind { get; init; } = "layer";

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Title { get; init; }

    public required string ServiceName { get; init; }

    public string? FolderId { get; init; }

    public int? LayerIndex { get; init; }

    public required string Target { get; init; }
}

internal sealed record CatalogStyleSearchItem
{
    public string Kind { get; init; } = "style";

    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Title { get; init; }

    public required IReadOnlyList<string> Encodings { get; init; }

    public required string Target { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApiResponse<CatalogSearchResponse>))]
[JsonSerializable(typeof(ApiResponse<object>))]
internal sealed partial class CatalogSearchJsonContext : JsonSerializerContext;

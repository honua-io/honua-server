// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Console.Domain;

namespace Honua.Server.Features.Console.Services;

internal static class ConsoleContentSelection
{
    private const int MaxLimit = 200;
    private const string CursorPrefix = "v2:";

    public const string AllowedSortValues = "id:asc, modified:desc, modified:asc, title:asc, title:desc";

    public static ConsoleContentListResult Page(IEnumerable<ConsoleContentItem> source, ConsoleContentQuery query)
    {
        var limit = query.Limit <= 0 ? 25 : Math.Min(query.Limit, MaxLimit);
        var matchingBase = ApplyBaseFilters(source, query).ToList();
        var typeCounts = ComputeTypeCounts(matchingBase);
        var filtered = OrderItems(ApplyTypeFilter(matchingBase, query.ItemTypes), query.Sort).ToList();
        var startIndex = ResolveCursorIndex(query.Cursor, query.Sort, filtered.Count);
        var page = filtered.Skip(startIndex).Take(limit).ToList();
        string? nextCursor = null;
        if (startIndex + page.Count < filtered.Count)
        {
            nextCursor = EncodeCursor(query.Sort, startIndex + page.Count);
        }

        return new ConsoleContentListResult
        {
            Items = page,
            Total = filtered.Count,
            NextCursor = nextCursor,
            TypeCounts = typeCounts,
        };
    }

    public static bool TryParseSort(string? raw, out ConsoleContentSort sort)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            sort = ConsoleContentSort.IdAsc;
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "id":
            case "id:asc":
            case "id_asc":
                sort = ConsoleContentSort.IdAsc;
                return true;
            case "modified":
            case "modified:desc":
            case "modified_desc":
            case "-modified":
                sort = ConsoleContentSort.ModifiedDesc;
                return true;
            case "modified:asc":
            case "modified_asc":
            case "+modified":
                sort = ConsoleContentSort.ModifiedAsc;
                return true;
            case "title":
            case "title:asc":
            case "title_asc":
            case "+title":
                sort = ConsoleContentSort.TitleAsc;
                return true;
            case "title:desc":
            case "title_desc":
            case "-title":
                sort = ConsoleContentSort.TitleDesc;
                return true;
            default:
                sort = default;
                return false;
        }
    }

    public static bool IsValidCursor(string? cursor) => IsValidCursor(cursor, ConsoleContentSort.IdAsc);

    public static bool IsValidCursor(string? cursor, ConsoleContentSort expectedSort)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return true;
        }

        return DecodeCursor(cursor) is { } parsed && parsed.Sort == expectedSort;
    }

    private static IEnumerable<ConsoleContentItem> ApplyBaseFilters(IEnumerable<ConsoleContentItem> source, ConsoleContentQuery query)
    {
        if (query.Visibilities is { Count: > 0 } visibilities)
        {
            source = source.Where(i => visibilities.Contains(i.Visibility));
        }
        if (!string.IsNullOrWhiteSpace(query.OwnerId))
        {
            source = source.Where(i => string.Equals(i.OwnerId, query.OwnerId, StringComparison.Ordinal));
        }
        if (!string.IsNullOrWhiteSpace(query.Namespace))
        {
            source = source.Where(i => string.Equals(i.Namespace, query.Namespace, StringComparison.Ordinal));
        }
        if (!string.IsNullOrWhiteSpace(query.Tag))
        {
            var tag = query.Tag.Trim();
            source = source.Where(i => i.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)));
        }
        if (!string.IsNullOrWhiteSpace(query.SearchTerm))
        {
            var term = query.SearchTerm.Trim();
            source = source.Where(i => Matches(i, term));
        }

        return source;
    }

    private static IEnumerable<ConsoleContentItem> ApplyTypeFilter(
        IEnumerable<ConsoleContentItem> source,
        IReadOnlyList<ConsoleContentItemType>? types)
        => types is { Count: > 0 }
            ? source.Where(i => types.Contains(i.ItemType))
            : source;

    private static IOrderedEnumerable<ConsoleContentItem> OrderItems(IEnumerable<ConsoleContentItem> items, ConsoleContentSort sort)
        => sort switch
        {
            ConsoleContentSort.ModifiedDesc => items
                .OrderByDescending(static i => i.UpdatedAt.HasValue)
                .ThenByDescending(static i => i.UpdatedAt)
                .ThenBy(static i => i.Id, StringComparer.Ordinal),
            ConsoleContentSort.ModifiedAsc => items
                .OrderByDescending(static i => i.UpdatedAt.HasValue)
                .ThenBy(static i => i.UpdatedAt)
                .ThenBy(static i => i.Id, StringComparer.Ordinal),
            ConsoleContentSort.TitleAsc => items
                .OrderBy(SortTitle, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static i => i.Id, StringComparer.Ordinal),
            ConsoleContentSort.TitleDesc => items
                .OrderByDescending(SortTitle, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static i => i.Id, StringComparer.Ordinal),
            _ => items.OrderBy(static i => i.Id, StringComparer.Ordinal),
        };

    private static string SortTitle(ConsoleContentItem item)
        => string.IsNullOrWhiteSpace(item.Title) ? item.Name : item.Title;

    private static Dictionary<string, int> ComputeTypeCounts(List<ConsoleContentItem> items)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = FormatItemType(item.ItemType);
            counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;
        }

        return counts;
    }

    private static string FormatItemType(ConsoleContentItemType type) => type switch
    {
        ConsoleContentItemType.Service => "service",
        ConsoleContentItemType.Layer => "layer",
        ConsoleContentItemType.Map => "map",
        ConsoleContentItemType.Dashboard => "dashboard",
        ConsoleContentItemType.Report => "report",
        ConsoleContentItemType.App => "app",
        ConsoleContentItemType.OpenData => "open-data",
        ConsoleContentItemType.Dataset => "dataset",
        _ => type.ToString().ToLowerInvariant(),
    };

    private static bool Matches(ConsoleContentItem item, string term)
        => item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
            || (item.Title is { } title && title.Contains(term, StringComparison.OrdinalIgnoreCase))
            || (item.Description is { } description && description.Contains(term, StringComparison.OrdinalIgnoreCase))
            || item.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static int ResolveCursorIndex(string? cursor, ConsoleContentSort sort, int totalCount)
        => DecodeCursor(cursor) is { } parsed && parsed.Sort == sort
            ? Math.Clamp(parsed.Index, 0, totalCount)
            : 0;

    private static (ConsoleContentSort Sort, int Index)? DecodeCursor(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return null;
        }

        Span<byte> buffer = stackalloc byte[64];
        if (!Convert.TryFromBase64String(cursor, buffer, out var written))
        {
            return null;
        }

        var decoded = Encoding.UTF8.GetString(buffer[..written]);
        if (decoded.StartsWith(CursorPrefix, StringComparison.Ordinal))
        {
            var parts = decoded[CursorPrefix.Length..].Split(':');
            return parts.Length == 2
                && TryParseSortToken(parts[0], out var sort)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                ? (sort, index)
                : null;
        }

        return int.TryParse(decoded, NumberStyles.None, CultureInfo.InvariantCulture, out var legacyIndex)
            ? (ConsoleContentSort.IdAsc, legacyIndex)
            : null;
    }

    private static string EncodeCursor(ConsoleContentSort sort, int index)
    {
        var raw = sort == ConsoleContentSort.IdAsc
            ? index.ToString(CultureInfo.InvariantCulture)
            : $"{CursorPrefix}{FormatSortToken(sort)}:{index.ToString(CultureInfo.InvariantCulture)}";
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    private static string FormatSortToken(ConsoleContentSort sort) => sort switch
    {
        ConsoleContentSort.ModifiedDesc => "mod-desc",
        ConsoleContentSort.ModifiedAsc => "mod-asc",
        ConsoleContentSort.TitleAsc => "title-asc",
        ConsoleContentSort.TitleDesc => "title-desc",
        _ => "id-asc",
    };

    private static bool TryParseSortToken(string token, out ConsoleContentSort sort)
    {
        switch (token)
        {
            case "id-asc":
                sort = ConsoleContentSort.IdAsc;
                return true;
            case "mod-desc":
                sort = ConsoleContentSort.ModifiedDesc;
                return true;
            case "mod-asc":
                sort = ConsoleContentSort.ModifiedAsc;
                return true;
            case "title-asc":
                sort = ConsoleContentSort.TitleAsc;
                return true;
            case "title-desc":
                sort = ConsoleContentSort.TitleDesc;
                return true;
            default:
                sort = default;
                return false;
        }
    }
}

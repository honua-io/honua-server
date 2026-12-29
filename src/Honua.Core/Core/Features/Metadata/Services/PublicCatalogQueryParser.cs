// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Metadata.Domain;

namespace Honua.Core.Features.Metadata.Services;

public static partial class PublicCatalogQueryParser
{
    private const string TokenVersionPrefix = "cat1:";

    private readonly record struct ParseOutcome<T>(T Value, string? Error)
    {
        public bool IsValid => Error is null;
    }

    private sealed record ParsedFacetFilters
    {
        public required IReadOnlyList<string> Types { get; init; }
        public required IReadOnlyList<string> Protocols { get; init; }
        public required IReadOnlyList<string> Folders { get; init; }
        public required IReadOnlyList<string> Tags { get; init; }
        public required IReadOnlyList<string> Owners { get; init; }
    }

    private sealed record ParsedPageControls
    {
        public PublicCatalogBbox? Bbox { get; init; }
        public PublicCatalogTemporalRange? Datetime { get; init; }
        public PublicCatalogSortOrder Sort { get; init; }
        public int Limit { get; init; }
        public PublicCatalogCursor? Cursor { get; init; }
    }

    public static PublicCatalogParseResult Parse(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        var text = ReadSearchText(parameters);
        if (!text.IsValid)
        {
            return PublicCatalogParseResult.Fail(text.Error!);
        }

        var facets = ReadFacetFilters(parameters);
        if (!facets.IsValid)
        {
            return PublicCatalogParseResult.Fail(facets.Error!);
        }

        var controls = ReadPageControls(parameters);
        if (!controls.IsValid)
        {
            return PublicCatalogParseResult.Fail(controls.Error!);
        }

        return PublicCatalogParseResult.Ok(new PublicCatalogQuery
        {
            Text = text.Value,
            Types = facets.Value.Types,
            Protocols = facets.Value.Protocols,
            Folders = facets.Value.Folders,
            Tags = facets.Value.Tags,
            Owners = facets.Value.Owners,
            Bbox = controls.Value.Bbox,
            Datetime = controls.Value.Datetime,
            Sort = controls.Value.Sort,
            Limit = controls.Value.Limit,
            Cursor = controls.Value.Cursor,
        });
    }

    public static string FormatContinuationToken(int offset)
    {
        var payload = Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{TokenVersionPrefix}{offset}"));
        return Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static PublicCatalogCursorParseResult ParseContinuationToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PublicCatalogCursorParseResult.Ok(null);
        }

        var decoded = DecodeBase64UrlToken(raw.Trim());
        if (decoded is null || !decoded.StartsWith(TokenVersionPrefix, StringComparison.Ordinal))
        {
            return PublicCatalogCursorParseResult.Fail("Invalid 'cursor' continuation token.");
        }

        if (!int.TryParse(
            decoded.AsSpan(TokenVersionPrefix.Length),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var parsed) || parsed > PublicCatalogLimits.MaxOffset)
        {
            return PublicCatalogCursorParseResult.Fail("Invalid 'cursor' continuation token.");
        }

        return PublicCatalogCursorParseResult.Ok(new PublicCatalogCursor(parsed));
    }

    private static string? DecodeBase64UrlToken(string trimmed)
    {
        if (trimmed.Length > 128)
        {
            return null;
        }

        var padded = trimmed.Replace('-', '+').Replace('_', '/');
        var mod = padded.Length % 4;
        if (mod == 1)
        {
            return null;
        }

        if (mod > 1)
        {
            padded = padded.PadRight(padded.Length + (4 - mod), '=');
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static ParseOutcome<string?> ReadSearchText(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters)
    {
        var raw = ReadSingle(parameters, "q");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(null, null);
        }

        var trimmed = raw.Trim();
        return trimmed.Length > PublicCatalogLimits.MaxTextLength
            ? new(null, $"'q' must be {PublicCatalogLimits.MaxTextLength} characters or fewer.")
            : new(trimmed, null);
    }

    private static ParseOutcome<ParsedFacetFilters> ReadFacetFilters(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters)
    {
        var types = ReadTypes(parameters);
        if (!types.IsValid) return new(null!, types.Error);

        var protocols = ReadProtocols(parameters);
        if (!protocols.IsValid) return new(null!, protocols.Error);

        var folders = ReadTokenList(parameters, "folder");
        if (!folders.IsValid) return new(null!, folders.Error);

        var tags = ReadTokenList(parameters, "tag");
        if (!tags.IsValid) return new(null!, tags.Error);

        var owners = ReadTokenList(parameters, "owner");
        if (!owners.IsValid) return new(null!, owners.Error);

        return new(new ParsedFacetFilters
        {
            Types = types.Value,
            Protocols = protocols.Value,
            Folders = folders.Value,
            Tags = tags.Value,
            Owners = owners.Value,
        }, null);
    }

    private static ParseOutcome<ParsedPageControls> ReadPageControls(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters)
    {
        var bbox = ReadBbox(ReadSingle(parameters, "bbox"));
        if (!bbox.IsValid) return new(null!, bbox.Error);

        var rawTime = ReadSingle(parameters, "datetime") ?? ReadSingle(parameters, "time");
        var datetime = ReadDatetime(rawTime);
        if (!datetime.IsValid) return new(null!, datetime.Error);

        var sort = ReadSortOrder(ReadSingle(parameters, "sort"));
        if (!sort.IsValid) return new(null!, sort.Error);

        var limit = ReadLimit(ReadSingle(parameters, "limit"));
        if (!limit.IsValid) return new(null!, limit.Error);

        var cursor = ParseContinuationToken(ReadSingle(parameters, "cursor"));
        if (!cursor.IsValid)
        {
            return new(null!, "Invalid 'cursor' continuation token.");
        }

        return new(new ParsedPageControls
        {
            Bbox = bbox.Value,
            Datetime = datetime.Value,
            Sort = sort.Value,
            Limit = limit.Value,
            Cursor = cursor.Cursor,
        }, null);
    }

    private static string? ReadSingle(
        IReadOnlyDictionary<string, IReadOnlyList<string>> parameters,
        string key)
    {
        if (!parameters.TryGetValue(key, out var values) || values.Count == 0)
        {
            return null;
        }

        for (var i = 0; i < values.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(values[i]))
            {
                return values[i];
            }
        }

        return null;
    }
}

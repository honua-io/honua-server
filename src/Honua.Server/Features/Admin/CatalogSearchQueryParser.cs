// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal sealed record CatalogSearchParseResult
{
    public CatalogSearchQuery? Query { get; init; }

    public string? Error { get; init; }

    public bool IsSuccess => Query is not null && Error is null;

    public static CatalogSearchParseResult Ok(CatalogSearchQuery query) => new() { Query = query };

    public static CatalogSearchParseResult Fail(string error) => new() { Error = error };
}

internal static class CatalogSearchQueryParser
{
    private const string CursorPrefix = "v1:";

    private readonly record struct ValueParseResult<T>(T Value, string? Error)
    {
        public bool IsValid => Error is null;
    }

    internal static CatalogSearchParseResult Parse(IQueryCollection query)
    {
        var text = NormalizeText(QueryFilterParsers.GetString(query, "q"));
        if (text is { Length: > CatalogListLimits.MaxNameQueryLength })
        {
            return CatalogSearchParseResult.Fail($"'q' must be at most {CatalogListLimits.MaxNameQueryLength} characters.");
        }

        var limit = ParseLimit(query);
        if (!limit.IsValid) return CatalogSearchParseResult.Fail(limit.Error!);

        var offset = ParseOffset(query);
        if (!offset.IsValid) return CatalogSearchParseResult.Fail(offset.Error!);

        var groups = ParseGroups(query);
        if (!groups.IsValid) return CatalogSearchParseResult.Fail(groups.Error!);

        var environment = ParseEnvironment(query);
        if (!environment.IsValid) return CatalogSearchParseResult.Fail(environment.Error!);

        return CatalogSearchParseResult.Ok(new CatalogSearchQuery
        {
            Text = text,
            FolderId = QueryFilterParsers.GetString(query, "folderId")?.Trim() ?? string.Empty,
            Environment = environment.Value,
            Groups = groups.Value,
            Limit = limit.Value,
            Offset = offset.Value,
        });
    }

    internal static string EncodeCursor(int offset)
    {
        var raw = Encoding.UTF8.GetBytes($"{CursorPrefix}{offset.ToString(CultureInfo.InvariantCulture)}");
        return Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static int? DecodeCursor(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return 0;
        }

        var padded = token.Replace('-', '+').Replace('_', '/');
        var remainder = padded.Length % 4;
        if (remainder != 0)
        {
            padded = padded.PadRight(padded.Length + (4 - remainder), '=');
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            if (!decoded.StartsWith(CursorPrefix, StringComparison.Ordinal))
            {
                return null;
            }

            var valueSpan = decoded.AsSpan(CursorPrefix.Length);
            if (int.TryParse(valueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                && parsed <= CatalogSearchLimits.MaxOffset)
            {
                return parsed;
            }

            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? NormalizeText(string? raw)
    {
        var trimmed = raw?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static ValueParseResult<int> ParseLimit(IQueryCollection query)
    {
        if (!QueryFilterParsers.TryParseInt(query, "limit", out var parsed, out var parseError))
        {
            return new(0, parseError);
        }

        var limit = parsed ?? CatalogSearchLimits.DefaultLimit;
        return limit is < 1 or > CatalogSearchLimits.MaxLimit
            ? new(0, $"'limit' must be from 1 to {CatalogSearchLimits.MaxLimit}.")
            : new(limit, null);
    }

    private static ValueParseResult<int> ParseOffset(IQueryCollection query)
    {
        var cursor = QueryFilterParsers.GetString(query, "cursor");
        var decoded = DecodeCursor(cursor);
        return decoded is { } offset
            ? new(offset, null)
            : new(0, "Invalid 'cursor' continuation token.");
    }

    private static ValueParseResult<CatalogSearchGroups> ParseGroups(IQueryCollection query)
    {
        var raw = QueryFilterParsers.GetString(query, "types");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new(CatalogSearchGroups.All, null);
        }

        var resolved = CatalogSearchGroups.None;
        foreach (var token in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var flag = ParseGroupToken(token);
            if (flag == CatalogSearchGroups.None)
            {
                return new(CatalogSearchGroups.None, "'types' must contain only folders, services, layers, or styles.");
            }

            resolved |= flag;
        }

        return new(resolved == CatalogSearchGroups.None ? CatalogSearchGroups.All : resolved, null);
    }

    private static CatalogSearchGroups ParseGroupToken(string token) => token.ToLowerInvariant() switch
    {
        "folders" => CatalogSearchGroups.Folders,
        "services" => CatalogSearchGroups.Services,
        "layers" => CatalogSearchGroups.Layers,
        "styles" => CatalogSearchGroups.Styles,
        _ => CatalogSearchGroups.None,
    };

    private static ValueParseResult<string?> ParseEnvironment(IQueryCollection query)
    {
        var environment = NormalizeText(QueryFilterParsers.GetString(query, "environment"));
        return environment is null || LayerPublicationNamespace.IsValid(environment)
            ? new(environment, null)
            : new(null, "Invalid 'environment'. Use 1-128 ASCII letters, digits, '.', '_' or '-'.");
    }
}

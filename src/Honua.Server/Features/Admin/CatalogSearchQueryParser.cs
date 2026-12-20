// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Admin;

internal static class CatalogSearchQueryParser
{
    private const string CursorPrefix = "v1:";

    internal static bool TryParse(
        IQueryCollection query,
        out CatalogSearchQuery parsed,
        out string error)
    {
        parsed = new CatalogSearchQuery();
        var text = NormalizeText(QueryFilterParsers.GetString(query, "q"));
        if (text is { Length: > CatalogListLimits.MaxNameQueryLength })
        {
            error = $"'q' must be at most {CatalogListLimits.MaxNameQueryLength} characters.";
            return false;
        }

        if (!TryParseLimit(query, out var limit, out error)
            || !TryParseOffset(query, out var offset, out error)
            || !TryParseGroups(query, out var groups, out error)
            || !TryParseEnvironment(query, out var environment, out error))
        {
            return false;
        }

        parsed = new CatalogSearchQuery
        {
            Text = text,
            FolderId = QueryFilterParsers.GetString(query, "folderId")?.Trim() ?? string.Empty,
            Environment = environment,
            Groups = groups,
            Limit = limit,
            Offset = offset,
        };
        error = string.Empty;
        return true;
    }

    internal static string EncodeCursor(int offset)
    {
        var raw = Encoding.UTF8.GetBytes($"{CursorPrefix}{offset.ToString(CultureInfo.InvariantCulture)}");
        return Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static bool TryDecodeCursor(string? token, out int offset)
    {
        offset = 0;
        if (string.IsNullOrWhiteSpace(token))
        {
            return true;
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
                return false;
            }

            var valueSpan = decoded.AsSpan(CursorPrefix.Length);
            return int.TryParse(valueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out offset)
                && offset <= CatalogSearchLimits.MaxOffset;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? NormalizeText(string? raw)
    {
        var trimmed = raw?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static bool TryParseLimit(IQueryCollection query, out int limit, out string error)
    {
        limit = CatalogSearchLimits.DefaultLimit;
        if (!QueryFilterParsers.TryParseInt(query, "limit", out var parsed, out error))
        {
            return false;
        }

        limit = parsed ?? CatalogSearchLimits.DefaultLimit;
        if (limit < 1 || limit > CatalogSearchLimits.MaxLimit)
        {
            error = $"'limit' must be from 1 to {CatalogSearchLimits.MaxLimit}.";
            return false;
        }

        return true;
    }

    private static bool TryParseOffset(IQueryCollection query, out int offset, out string error)
    {
        offset = 0;
        error = string.Empty;
        var cursor = QueryFilterParsers.GetString(query, "cursor");
        if (TryDecodeCursor(cursor, out offset))
        {
            return true;
        }

        error = "Invalid 'cursor' continuation token.";
        return false;
    }

    private static bool TryParseGroups(IQueryCollection query, out CatalogSearchGroups groups, out string error)
    {
        groups = CatalogSearchGroups.All;
        error = string.Empty;
        var raw = QueryFilterParsers.GetString(query, "types");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var resolved = CatalogSearchGroups.None;
        foreach (var token in raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var flag = ParseGroupToken(token);
            if (flag == CatalogSearchGroups.None)
            {
                error = "'types' must contain only folders, services, layers, or styles.";
                return false;
            }

            resolved |= flag;
        }

        groups = resolved == CatalogSearchGroups.None ? CatalogSearchGroups.All : resolved;
        return true;
    }

    private static CatalogSearchGroups ParseGroupToken(string token) => token.ToLowerInvariant() switch
    {
        "folders" => CatalogSearchGroups.Folders,
        "services" => CatalogSearchGroups.Services,
        "layers" => CatalogSearchGroups.Layers,
        "styles" => CatalogSearchGroups.Styles,
        _ => CatalogSearchGroups.None,
    };

    private static bool TryParseEnvironment(IQueryCollection query, out string? environment, out string error)
    {
        environment = NormalizeText(QueryFilterParsers.GetString(query, "environment"));
        error = string.Empty;
        if (environment is null || LayerPublicationNamespace.IsValid(environment))
        {
            return true;
        }

        error = "Invalid 'environment'. Use 1-128 ASCII letters, digits, '.', '_' or '-'.";
        return false;
    }
}

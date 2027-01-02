// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;

namespace Honua.Core.Features.Migration.Services;

internal static class MigrationStableIds
{
    public static string Slugify(string value)
    {
        var trimmed = value.Trim();
        var buffer = new char[trimmed.Length];
        var length = 0;
        var lastWasSeparator = false;
        var droppedNonAscii = false;

        foreach (var ch in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                buffer[length++] = char.ToLowerInvariant(ch);
                lastWasSeparator = false;
                continue;
            }

            droppedNonAscii |= !char.IsAscii(ch);
            if (!lastWasSeparator && length > 0)
            {
                buffer[length++] = '-';
                lastWasSeparator = true;
            }
        }

        while (length > 0 && buffer[length - 1] == '-')
        {
            length--;
        }

        if (length == 0)
        {
            return trimmed.Length == 0 ? "unnamed" : $"unnamed-{ShortStableHash(trimmed)}";
        }

        var slug = new string(buffer, 0, length);
        return droppedNonAscii ? $"{slug}-{ShortStableHash(trimmed)}" : slug;
    }

    private static string ShortStableHash(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
    }

    public static Func<string, string> CreateResolver(IEnumerable<string> rawIdentifiers)
        => CreateResolver(rawIdentifiers, Slugify);

    public static Func<string, string> CreateResolver(
        IEnumerable<string> rawIdentifiers,
        Func<string, string> slugify)
    {
        var groups = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var raw in rawIdentifiers)
        {
            var trimmed = raw.Trim();
            var baseId = slugify(trimmed);
            if (!groups.TryGetValue(baseId, out var members))
            {
                members = new HashSet<string>(StringComparer.Ordinal);
                groups[baseId] = members;
            }

            members.Add(trimmed);
        }

        return value =>
        {
            var trimmed = value.Trim();
            var baseId = slugify(trimmed);
            return groups.TryGetValue(baseId, out var members) && members.Count > 1
                ? $"{baseId}-{ShortStableHash(trimmed)}"
                : baseId;
        };
    }
}

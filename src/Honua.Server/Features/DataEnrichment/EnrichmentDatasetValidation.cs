// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.EnrichmentCatalog.Domain;
using Honua.Core.Features.Licensing.Domain;

namespace Honua.Server.Features.DataEnrichment;

internal static partial class EnrichmentDatasetValidation
{
    private const int MaxIdLength = 100;
    private const int MaxTitleLength = 200;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    public static bool TryValidateId(string? id, out string error)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            error = "id is required.";
            return false;
        }

        if (id.Length > MaxIdLength)
        {
            error = $"id must be {MaxIdLength} characters or fewer.";
            return false;
        }

        if (!IdPattern().IsMatch(id))
        {
            error = "id must be a lowercase slug (letters, digits, hyphens) starting with a letter or digit.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryValidateTitle(string? title, out string error)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            error = "title is required.";
            return false;
        }

        if (title.Length > MaxTitleLength)
        {
            error = $"title must be {MaxTitleLength} characters or fewer.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryValidateCategory(string? category, out string normalized, out string error)
    {
        normalized = EnrichmentDatasetCategories.Boundary;
        if (string.IsNullOrWhiteSpace(category))
        {
            error = string.Empty;
            return true;
        }

        if (!EnrichmentDatasetCategories.IsValid(category))
        {
            error = "category must be one of: boundary, demographic, poi.";
            return false;
        }

        normalized = category.Trim().ToLowerInvariant();
        error = string.Empty;
        return true;
    }

    public static bool TryValidatePredicate(string? predicate, out string normalized, out string error)
    {
        normalized = "intersects";
        if (string.IsNullOrWhiteSpace(predicate))
        {
            error = string.Empty;
            return true;
        }

        normalized = predicate.Trim().ToLowerInvariant();
        if (normalized is not ("intersects" or "contains" or "within" or "dwithin"))
        {
            error = "defaultPredicate must be one of: intersects, contains, within, dwithin.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryValidateLayerId(int? layerId, out string error)
    {
        if (layerId is not { } id || id < 0)
        {
            error = "layerId must be a non-negative layer identifier.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    // The enrich handler refuses a non-positive or non-finite within-distance, so a stored default like that
    // would fail every request that relies on it.
    public static string? DistanceMetersError(double? distanceMeters)
        => distanceMeters is { } distance && (!double.IsFinite(distance) || distance <= 0d)
            ? "distanceMeters must be a positive number of meters."
            : null;

    public static string? DefaultDistanceMetersError(string? predicate, double? distanceMeters, double maxDWithinDistanceMeters)
        => DistanceMetersError(distanceMeters)
            ?? (string.Equals(predicate?.Trim(), "dwithin", StringComparison.OrdinalIgnoreCase) && distanceMeters > maxDWithinDistanceMeters
                ? $"distanceMeters must not exceed {maxDWithinDistanceMeters} meters."
                : null);

    public static string? AttributionError(string? attribution)
    {
        if (string.IsNullOrEmpty(attribution))
        {
            return null;
        }

        foreach (var ch in attribution)
        {
            if (char.IsControl(ch) || ch is '\u2028' or '\u2029')
            {
                return "attribution must be a single line of printable characters without control characters.";
            }
        }

        return null;
    }

    public static string? FormatAttributionHeaderValue(string? attribution)
    {
        if (string.IsNullOrWhiteSpace(attribution))
        {
            return null;
        }

        var builder = new StringBuilder(attribution.Length);
        var pendingSpace = false;
        foreach (var rune in attribution.EnumerateRunes())
        {
            if (IsDisallowedHeaderRune(rune) || rune.Value == ' ')
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            AppendAsciiSafeRune(builder, rune);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static bool IsDisallowedHeaderRune(Rune rune)
        => Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029;

    private static void AppendAsciiSafeRune(StringBuilder builder, Rune rune)
    {
        if (rune.Value == '%')
        {
            builder.Append("%25");
            return;
        }

        if (rune.IsAscii)
        {
            builder.Append((char)rune.Value);
            return;
        }

        Span<byte> utf8 = stackalloc byte[4];
        var written = rune.EncodeToUtf8(utf8);
        for (var i = 0; i < written; i++)
        {
            builder.Append('%');
            builder.Append(utf8[i].ToString("X2", CultureInfo.InvariantCulture));
        }
    }

    public static bool TryValidateMinimumEdition(string? minimumEdition, out HonuaEdition edition, out string error)
    {
        edition = HonuaEdition.Pro;
        if (string.IsNullOrWhiteSpace(minimumEdition))
        {
            error = string.Empty;
            return true;
        }

        // One name only: Enum.TryParse also takes "5", "-1" or "Community,Enterprise".
        var name = Enum.GetNames<HonuaEdition>()
            .FirstOrDefault(candidate => string.Equals(candidate, minimumEdition.Trim(), StringComparison.OrdinalIgnoreCase));
        if (name is null || !Enum.TryParse(name, out edition))
        {
            edition = HonuaEdition.Pro;
            error = "minimumEdition must be one of: Community, Pro, Enterprise.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}

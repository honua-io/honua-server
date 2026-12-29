// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Stac;

namespace Honua.Protocols.Stac.Services;

internal static class StacItemIdWhereBuilder
{
    public static ImmutableArray<MetadataV2Field> GetCandidateFields(MetadataV2Object resource)
    {
        var source = StacItemIdentity.Resolve(resource);
        if (source.Field is null)
        {
            return ImmutableArray<MetadataV2Field>.Empty;
        }

        if (!source.IsDeclaredIdentity)
        {
            return ImmutableArray.Create(source.Field);
        }

        // A blank declared identity is published as the object id. Include the primary
        // key so a client can fetch that published id, while rows with a real identity
        // still fail the published-id check in the query executor.
        var primary = resource.FindPrimaryIdField();
        if (primary is null ||
            string.Equals(primary.Name, source.Field.Name, StringComparison.OrdinalIgnoreCase))
        {
            return ImmutableArray.Create(source.Field);
        }

        return ImmutableArray.Create(source.Field, primary);
    }

    public static IReadOnlyList<string> UnboundAttributeNames(MetadataV2Object resource)
    {
        var source = StacItemIdentity.Resolve(resource);
        if (source.IsDeclaredIdentity &&
            source.Field is { } field &&
            !string.IsNullOrWhiteSpace(field.Name))
        {
            return [field.Name];
        }

        return StacItemIdentity.CanonicalNames;
    }

    public static string BuildUnboundAttributePredicate(MetadataV2Object resource)
        => string.Join(
            " OR ",
            UnboundAttributeNames(resource).Select(static name =>
                $"attributes->>'{name.Replace("'", "''", StringComparison.Ordinal)}' = @p0"));

    private static readonly HashSet<string> ReservedWhereKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "select", "from", "where", "and", "or", "not", "in", "is", "null", "true", "false",
        "like", "between", "order", "group", "by", "having", "limit", "offset", "as", "on",
        "join", "union", "all", "distinct", "case", "when", "then", "else", "end", "table",
        "user", "index", "key", "check", "default"
    };

    public static bool TryBuildFieldMatch(
        MetadataV2Field field,
        ImmutableArray<string> itemIds,
        out string where)
    {
        var literals = itemIds
            .Select(itemId => TryFormatLiteral(field.Type, itemId, out var literal) ? literal : null)
            .Where(static literal => literal is not null)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (literals.Length == 0)
        {
            where = string.Empty;
            return false;
        }

        var columnRef = FormatWhereIdentifier(field.Name);
        where = literals.Length == 1
            ? $"{columnRef} = {literals[0]}"
            : $"{columnRef} IN ({string.Join(", ", literals)})";
        return true;
    }

    private static string FormatWhereIdentifier(string fieldName)
    {
        if (IsSimpleUnquotedIdentifier(fieldName) && !ReservedWhereKeywords.Contains(fieldName))
        {
            return fieldName;
        }

        return SqlIdentifier.QuoteIdentifier(fieldName);
    }

    private static bool IsSimpleUnquotedIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var first = name[0];
        if (!((first is >= 'a' and <= 'z') || (first is >= 'A' and <= 'Z') || first == '_'))
        {
            return false;
        }

        for (var i = 1; i < name.Length; i++)
        {
            var ch = name[i];
            if (!((ch is >= 'a' and <= 'z') || (ch is >= 'A' and <= 'Z') || (ch is >= '0' and <= '9') || ch == '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static string Combine(string? existing, string added)
        => string.IsNullOrWhiteSpace(existing) ? added : $"({existing}) AND ({added})";

    private static bool TryFormatLiteral(MetadataV2FieldType fieldType, string itemId, out string literal)
    {
        switch (fieldType)
        {
            case MetadataV2FieldType.Integer
                when int.TryParse(itemId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer):
                literal = integer.ToString(CultureInfo.InvariantCulture);
                return true;
            case MetadataV2FieldType.BigInteger
                when long.TryParse(itemId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bigInteger):
                literal = bigInteger.ToString(CultureInfo.InvariantCulture);
                return true;
            case MetadataV2FieldType.Double or MetadataV2FieldType.Float
                when double.TryParse(itemId, NumberStyles.Float, CultureInfo.InvariantCulture, out var floatingPoint)
                     && double.IsFinite(floatingPoint):
                literal = floatingPoint.ToString("R", CultureInfo.InvariantCulture);
                return true;
            case MetadataV2FieldType.String or MetadataV2FieldType.Uuid or MetadataV2FieldType.Unknown:
                literal = $"'{itemId.Replace("'", "''", StringComparison.Ordinal)}'";
                return true;
            default:
                literal = string.Empty;
                return false;
        }
    }
}

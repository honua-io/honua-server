// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml.Linq;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private const int MaxStoredQueryDefinitionBytes = 64 * 1024;
    private const int MaxStoredQueryPlaceholders = 128;
    private const int MaxExpandedStoredQueryFilterLength = 1_048_576;

    private readonly record struct PlaceholderCursor(string Template, int Start);

    private static readonly string[] UnsupportedStoredQueryAttributes = ["srsName", "aliases", "featureVersion"];

    private static IResult? ValidateSupportedStoredQueryExpression(
        HttpContext context,
        (XElement RequestRoot, XElement DefinitionElement, XElement QueryExpressionText) expression)
    {
        if (CountLocalElements(expression.RequestRoot, "StoredQueryDefinition") > 1)
        {
            return UnsupportedStoredQueryClause(
                context, "StoredQueryDefinition", "multiple StoredQueryDefinition elements");
        }

        if (CountLocalElements(expression.DefinitionElement, "QueryExpressionText") > 1)
        {
            return UnsupportedStoredQueryClause(context, "QueryExpressionText", "multiple QueryExpressionText elements");
        }

        if (CountLocalElements(expression.QueryExpressionText, "Query") > 1)
        {
            return UnsupportedStoredQueryClause(context, "Query", "multiple Query elements");
        }

        var query = expression.QueryExpressionText.Elements()
            .First(static element => string.Equals(element.Name.LocalName, "Query", StringComparison.OrdinalIgnoreCase));
        foreach (var attributeName in UnsupportedStoredQueryAttributes)
        {
            if (HasNonEmptyAttribute(query, attributeName))
            {
                return UnsupportedStoredQueryClause(context, attributeName, $"Query {attributeName} attributes");
            }
        }

        if (CountLocalElements(query, "PropertyName") > 0)
        {
            return UnsupportedStoredQueryClause(context, "PropertyName", "Query PropertyName clauses");
        }

        return CountLocalElements(query, "SortBy") > 0
            ? UnsupportedStoredQueryClause(context, "SortBy", "Query SortBy clauses")
            : null;
    }

    private static int CountLocalElements(XElement parent, string localName)
        => parent.Elements().Count(element => string.Equals(element.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));

    private static bool HasNonEmptyAttribute(XElement element, string localName)
        => element.Attributes().Any(attribute =>
            string.Equals(attribute.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(attribute.Value));

    private static IResult UnsupportedStoredQueryClause(HttpContext context, string locator, string clauseDescription)
        => Wfs20ErrorResults.CreateBadRequest(
            context,
            "OperationNotSupported",
            $"Stored query definitions with {clauseDescription} are not supported.",
            locator);

    private static string? ValidateStoredQueryDefinitionBounds(
        StoredQueryDefinition definition, string serializedDefinition)
    {
        if (Encoding.UTF8.GetByteCount(serializedDefinition) > MaxStoredQueryDefinitionBytes)
        {
            return $"Stored query definition exceeds the maximum size of {MaxStoredQueryDefinitionBytes} bytes.";
        }

        if (string.IsNullOrEmpty(definition.FilterXml))
        {
            return null;
        }

        return ValidateFilterPlaceholders(definition.FilterXml, definition.Parameters);
    }

    private static string? ValidateFilterPlaceholders(
        string template, IReadOnlyList<StoredQueryParameter> parameters)
    {
        var declared = parameters.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        var count = 0;
        var position = 0;
        while ((position = template.IndexOf("${", position, StringComparison.Ordinal)) >= 0)
        {
            var end = template.IndexOf('}', position + 2);
            if (end < 0)
            {
                return "Stored query filter contains an unclosed '${' placeholder.";
            }

            var innerOpen = template.AsSpan(position + 2, end - (position + 2)).IndexOf("${", StringComparison.Ordinal);
            if (innerOpen >= 0)
            {
                return "Stored query filter contains an unclosed '${' placeholder.";
            }

            var name = template.AsSpan(position + 2, end - (position + 2)).ToString();
            if (!declared.Contains(name))
            {
                return $"Stored query filter references undeclared parameter '{name}'.";
            }

            if (++count > MaxStoredQueryPlaceholders)
            {
                return $"Stored query filter exceeds the maximum of {MaxStoredQueryPlaceholders} placeholders.";
            }

            position = end + 1;
        }

        return null;
    }

    internal static string? FindFirstMissingPlaceholderParameter(
        string template,
        IReadOnlyList<StoredQueryParameter> parameters,
        IReadOnlyDictionary<string, string> values)
    {
        if (parameters.Count == 0 || string.IsNullOrEmpty(template))
        {
            return null;
        }

        var declared = parameters.Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
        var position = 0;
        while ((position = template.IndexOf("${", position, StringComparison.Ordinal)) >= 0)
        {
            var end = template.IndexOf('}', position + 2);
            if (end < 0)
            {
                break;
            }

            var tokenSpan = template.AsSpan(position + 2, end - (position + 2));
            var nestedOpen = tokenSpan.IndexOf("${", StringComparison.Ordinal);
            if (nestedOpen >= 0)
            {
                position += 2 + nestedOpen;
                continue;
            }

            var name = tokenSpan.ToString();
            if (declared.Contains(name) && !values.ContainsKey(name))
            {
                return name;
            }

            position = end + 1;
        }

        return null;
    }

    internal static string? TryReplacePlaceholdersSinglePass(string template, Dictionary<string, string> values)
    {
        var builder = new StringBuilder(Math.Min(template.Length, MaxExpandedStoredQueryFilterLength));
        var position = 0;
        while (position < template.Length)
        {
            var start = template.IndexOf("${", position, StringComparison.Ordinal);
            if (start < 0)
            {
                return TryAppendBounded(builder, template.AsSpan(position))
                    ? builder.ToString()
                    : null;
            }

            if (!TryAppendBounded(builder, template.AsSpan(position, start - position)))
            {
                return null;
            }

            var nextPosition = TryAppendPlaceholderAt(new PlaceholderCursor(template, start), values, builder);
            if (nextPosition is null)
            {
                return null;
            }

            position = nextPosition.Value;
        }

        return builder.ToString();
    }

    private static int? TryAppendPlaceholderAt(
        PlaceholderCursor cursor, Dictionary<string, string> values, StringBuilder builder)
    {
        var (template, start) = cursor;
        var end = template.IndexOf('}', start + 2);
        if (end < 0)
        {
            return TryAppendBounded(builder, template.AsSpan(start)) ? template.Length : null;
        }

        var tokenSpan = template.AsSpan(start + 2, end - (start + 2));
        var nestedOpen = tokenSpan.IndexOf("${", StringComparison.Ordinal);
        if (nestedOpen >= 0)
        {
            return TryAppendBounded(builder, template.AsSpan(start, 2 + nestedOpen))
                ? start + 2 + nestedOpen
                : null;
        }

        if (values.TryGetValue(tokenSpan.ToString(), out var replacement))
        {
            return TryAppendBounded(builder, replacement) ? end + 1 : null;
        }

        return TryAppendBounded(builder, template.AsSpan(start, 2)) ? start + 2 : null;
    }

    private static bool TryAppendBounded(StringBuilder builder, ReadOnlySpan<char> value)
    {
        if (builder.Length + value.Length > MaxExpandedStoredQueryFilterLength)
        {
            return false;
        }

        builder.Append(value);
        return true;
    }
}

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

    // Name is null for an opener that has no closing brace of its own.
    private readonly record struct PlaceholderToken(int Start, int Next, string? Name);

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
        foreach (var token in EnumeratePlaceholders(template))
        {
            if (token.Name is null)
            {
                return "Stored query filter contains an unclosed '${' placeholder.";
            }

            if (!declared.Contains(token.Name))
            {
                return $"Stored query filter references undeclared parameter '{token.Name}'.";
            }

            if (++count > MaxStoredQueryPlaceholders)
            {
                return $"Stored query filter exceeds the maximum of {MaxStoredQueryPlaceholders} placeholders.";
            }
        }

        return null;
    }

    private static IEnumerable<PlaceholderToken> EnumeratePlaceholders(string template)
    {
        var position = 0;
        var end = -1;
        while ((position = template.IndexOf("${", position, StringComparison.Ordinal)) >= 0)
        {
            var nameStart = position + 2;
            if (end < nameStart)
            {
                end = template.IndexOf('}', nameStart);
            }

            if (end < 0)
            {
                yield return new PlaceholderToken(position, template.Length, null);
                yield break;
            }

            var nestedOpen = template.IndexOf("${", nameStart, end - nameStart, StringComparison.Ordinal);
            var next = nestedOpen >= 0 ? nestedOpen : end + 1;
            yield return new PlaceholderToken(position, next, nestedOpen >= 0 ? null : template[nameStart..end]);
            position = next;
        }
    }

    private static (string? TypeNames, string? Error) BindStoredQueryTypeNames(XElement query)
    {
        var typeNames = query.Attributes()
            .FirstOrDefault(attribute =>
                string.Equals(attribute.Name.LocalName, "typeNames", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attribute.Name.LocalName, "typeName", StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
        try
        {
            return (WfsTypeNameBinding.BindList(typeNames, WfsTypeNameBinding.InScopeOf(query), new WfsTypeNameBudget()), null);
        }
        catch (ArgumentException ex)
        {
            return (null, ex.Message);
        }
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
        return EnumeratePlaceholders(template)
            .Select(static token => token.Name)
            .FirstOrDefault(name => name is not null && declared.Contains(name) && !values.ContainsKey(name));
    }

    internal static string? TryReplacePlaceholdersSinglePass(string template, Dictionary<string, string> values)
    {
        var builder = new StringBuilder(Math.Min(template.Length, MaxExpandedStoredQueryFilterLength));
        var position = 0;
        foreach (var token in EnumeratePlaceholders(template))
        {
            var replacement = token.Name is not null && values.TryGetValue(token.Name, out var value)
                ? value.AsSpan()
                : template.AsSpan(token.Start, token.Next - token.Start);
            if (!TryAppendBounded(builder, template.AsSpan(position, token.Start - position)) ||
                !TryAppendBounded(builder, replacement))
            {
                return null;
            }

            position = token.Next;
        }

        return TryAppendBounded(builder, template.AsSpan(position)) ? builder.ToString() : null;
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

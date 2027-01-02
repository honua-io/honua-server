// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private readonly record struct MultiQueryPagingParameters
    {
        public required string[] TypeNames { get; init; }
        public string? Filter { get; init; }
        public string? CqlFilter { get; init; }
        public string? PropertyName { get; init; }
        public string? SortBy { get; init; }
        public string? SrsName { get; init; }
    }

    private readonly record struct MultiQueryKvpInput
    {
        public required string[] TypeNameTokens { get; init; }
        public string? PropertyName { get; init; }
        public string? Filter { get; init; }
        public string? SortBy { get; init; }
        public string? SrsName { get; init; }
    }

    private static bool NeedsMultiQueryPagingLinks(MultiQueryRequest request, long totalMatched)
    {
        if (request.MaxFeatures <= 0)
        {
            return false;
        }

        if (request.IsHitsRequest)
        {
            return request.Offset < totalMatched;
        }

        var nextOffset = (long)request.Offset + request.MaxFeatures;
        return (nextOffset < totalMatched && nextOffset <= int.MaxValue) || request.Offset > 0;
    }

    private static string? ResolveMultiQueryExportSortBy(MultiQueryRequest request) =>
        request.Queries.FirstOrDefault(static query => !string.IsNullOrWhiteSpace(query.SortBy))?.SortBy
            ?? request.SortBy;

    private static MultiQueryPagingParameters ExpandMultiQueryPagingParameters(
        ImmutableArray<WfsFeatureTypeDescriptor> publishedTypes,
        MultiQueryRequest request)
    {
        var cqlFilters = WfsCqlFilterHelper.ResolvePerTypeFilters(
            request.RequestFilters.CqlFilter, fesFilter: null, request.Queries.Count);
        var expanded = request.Queries
            .SelectMany((query, index) => ResolveRequestedFeatureTypes(publishedTypes, Wfs20Utilities.ParseTypeNames(query.TypeNames))
                .Select(featureType => (
                    TypeName: featureType.QualifiedName,
                    query.Filter,
                    CqlFilter: cqlFilters?[index],
                    query.PropertyName,
                    SortBy: query.SortBy ?? request.SortBy,
                    SrsName: query.SrsName ?? request.FallbackSrsName)))
            .ToArray();

        return new MultiQueryPagingParameters
        {
            TypeNames = expanded.Select(static entry => entry.TypeName).ToArray(),
            Filter = JoinMultiQueryValues(expanded.Select(static entry => entry.Filter)),
            CqlFilter = FormatMultiQueryScalar(expanded.Select(static entry => entry.CqlFilter)),
            PropertyName = JoinMultiQueryValues(expanded.Select(static entry => entry.PropertyName)),
            SortBy = FormatMultiQueryScalar(expanded.Select(static entry => entry.SortBy)),
            SrsName = FormatMultiQueryScalar(expanded.Select(static entry => entry.SrsName))
        };
    }

    private static string? JoinMultiQueryValues(IEnumerable<string?> values)
    {
        var items = values as string?[] ?? values.ToArray();
        return items.Any(static value => !string.IsNullOrEmpty(value))
            ? string.Join(";", items.Select(static value => value ?? string.Empty))
            : null;
    }

    private static string? FormatMultiQueryScalar(IEnumerable<string?> values)
    {
        var items = values as string?[] ?? values.ToArray();
        if (!items.Any(static value => !string.IsNullOrWhiteSpace(value)))
        {
            return null;
        }

        return items.All(value => string.Equals(value, items[0], StringComparison.Ordinal))
            ? items[0]
            : string.Join(";", items.Select(static value => value ?? string.Empty));
    }

    private readonly record struct ResolvedMultiQuery
    {
        public required bool IsXml { get; init; }
        public required Wfs20XmlQueryParameters[] Queries { get; init; }
    }

    private static ResolvedMultiQuery? ResolveMultiQuery(
        HttpContext context,
        MultiQueryKvpInput input)
    {
        if (TryGetMultiQueryXmlRequest(context, out var xmlQueries))
        {
            return new ResolvedMultiQuery { IsXml = true, Queries = xmlQueries };
        }

        return ParseMultiQueryKvp(input) is { } kvpQueries
            ? new ResolvedMultiQuery { IsXml = false, Queries = kvpQueries }
            : null;
    }

    private static Wfs20XmlQueryParameters[]? ParseMultiQueryKvp(MultiQueryKvpInput input)
    {
        if (input.TypeNameTokens.Length < 2)
        {
            return null;
        }

        var propertyTokens = SplitKvpMultiValue(input.PropertyName);
        var filterTokens = SplitKvpMultiValue(input.Filter);
        var sortByTokens = SplitKvpMultiValue(input.SortBy);
        var srsNameTokens = SplitKvpMultiValue(input.SrsName);
        if (!HasValidMultiQueryTokenCount(input.TypeNameTokens.Length, propertyTokens) ||
            !HasValidMultiQueryTokenCount(input.TypeNameTokens.Length, filterTokens) ||
            !HasValidMultiQueryTokenCount(input.TypeNameTokens.Length, sortByTokens) ||
            !HasValidMultiQueryTokenCount(input.TypeNameTokens.Length, srsNameTokens))
        {
            return null;
        }

        // A normal KVP request may name multiple types with one shared filter. Only treat the
        // request as a multi-query continuation when a per-query value is present. This is the
        // shape emitted by the XML multi-Query paging link.
        if (propertyTokens.Length < 2 && filterTokens.Length < 2 &&
            sortByTokens.Length < 2 && srsNameTokens.Length < 2)
        {
            return null;
        }

        return input.TypeNameTokens
            .Select((typeName, index) => new Wfs20XmlQueryParameters(
                typeName,
                ResolveMultiQueryToken(propertyTokens, index),
                ResolveMultiQueryToken(srsNameTokens, index),
                ResolveMultiQueryToken(filterTokens, index),
                ResolveMultiQueryToken(sortByTokens, index)))
            .ToArray();
    }

    private static bool HasValidMultiQueryTokenCount(int typeCount, string[] tokens)
        => tokens.Length <= 1 || tokens.Length == typeCount;

    private static string? ResolveMultiQueryToken(string[] tokens, int index)
    {
        if (tokens.Length == 0)
        {
            return null;
        }

        var value = tokens.Length == 1 ? tokens[0] : tokens[index];
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using WfsQueryException = Honua.Protocols.Ogc.Classic.Wfs20.Services.Wfs20Handler.WfsQueryException;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal readonly record struct WfsRequestFilters(
    string? CqlFilter = null,
    string? ViewParams = null,
    string? ViewParamsError = null);

internal static class WfsCqlFilterHelper
{
    private const string ViewParamsQueryKey = "viewparams";

    internal static WfsRequestFilters ReadRequestFilters(HttpContext? context)
    {
        if (context is null)
        {
            return default;
        }

        var cqlFilter = ReadRequestCqlFilter(context);
        var (viewParams, viewParamsError) = ReadRequestViewParams(context);
        return new WfsRequestFilters(cqlFilter, viewParams, viewParamsError);
    }

    internal static (string? Value, string? Error) ReadRequestViewParams(HttpContext? context)
    {
        if (context is null)
        {
            return (null, null);
        }

        var queryResult = ReadSingleViewParams(context.Request.Query);
        if (queryResult.Value is not null || queryResult.Error is not null)
        {
            return queryResult;
        }

        return context.Request.HasFormContentType
            ? ReadSingleViewParams(context.Request.Form)
            : (null, null);
    }

    private static string? ReadRequestCqlFilter(HttpContext context)
    {
        if (context.Request.HasFormContentType)
        {
            var formCql = ReadParameter(context.Request.Form, Wfs20Utilities.ParameterNames.CqlFilter);
            if (formCql.Found)
            {
                return formCql.Value;
            }
        }

        return ReadParameter(context.Request.Query, Wfs20Utilities.ParameterNames.CqlFilter).Value;
    }

    private static (bool Found, string? Value) ReadParameter(
        IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> pairs,
        string name)
    {
        foreach (var pair in pairs)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return (true, pair.Value.FirstOrDefault());
            }
        }

        return (false, null);
    }

    private static (string? Value, string? Error) ReadSingleViewParams(
        IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> pairs)
    {
        foreach (var pair in pairs)
        {
            if (!string.Equals(pair.Key, ViewParamsQueryKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (pair.Value.Count > 1)
            {
                return (null, "Duplicate VIEWPARAMS parameter is not allowed.");
            }

            return (pair.Value.FirstOrDefault(), null);
        }

        return (null, null);
    }

    internal static string?[]? ResolvePerTypeFilters(string? cqlFilter, string? fesFilter, int typeCount)
    {
        if (string.IsNullOrWhiteSpace(cqlFilter))
        {
            return null;
        }

        EnsureNoFesConflict(fesFilter);
        var tokens = OgcClassicCqlFilter.SplitTokens(cqlFilter);
        if (tokens.Length != 1 && tokens.Length != typeCount)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                $"CQL_FILTER must contain exactly 1 or {typeCount.ToString(CultureInfo.InvariantCulture)} filter(s), separated by semicolons, matching the number of TYPENAMES.",
                "cql_filter");
        }

        var perType = new string?[typeCount];
        for (var i = 0; i < typeCount; i++)
        {
            perType[i] = tokens.Length == 1 ? tokens[0] : tokens[i];
        }

        return perType;
    }

    internal static string? ResolveSingleTypeFilter(string? cqlFilter, string? fesFilter)
    {
        if (string.IsNullOrWhiteSpace(cqlFilter))
        {
            return null;
        }

        EnsureNoFesConflict(fesFilter);
        var tokens = OgcClassicCqlFilter.SplitTokens(cqlFilter);
        if (tokens.Length != 1)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                "CQL_FILTER must contain exactly 1 filter matching the requested feature type.",
                "cql_filter");
        }

        return tokens[0];
    }

    internal static void EnsureSingleExpressionForXmlQueries(string? cqlFilter)
    {
        if (!string.IsNullOrWhiteSpace(cqlFilter) && OgcClassicCqlFilter.SplitTokens(cqlFilter).Length != 1)
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                "CQL_FILTER on an XML GetFeature request must be a single expression; it applies to every Query.",
                "cql_filter");
        }
    }

    internal static SqlFragment? Translate(
        (IFilterExpressionService Service, ILogger? Logger) services,
        OgcClassicFilterFields fields,
        (string? CqlFilter, string? FesFilter) filters)
    {
        if (string.IsNullOrWhiteSpace(filters.CqlFilter))
        {
            return null;
        }

        EnsureNoFesConflict(filters.FesFilter);
        var (filter, error) = OgcClassicCqlFilter.Translate(services, fields, filters.CqlFilter);
        return error is null ? filter : throw new WfsQueryException("InvalidParameterValue", error, "cql_filter");
    }

    private static void EnsureNoFesConflict(string? fesFilter)
    {
        if (!string.IsNullOrWhiteSpace(fesFilter))
        {
            throw new WfsQueryException(
                "InvalidParameterValue",
                "FILTER and CQL_FILTER cannot be combined in the same request.",
                "cql_filter");
        }
    }
}

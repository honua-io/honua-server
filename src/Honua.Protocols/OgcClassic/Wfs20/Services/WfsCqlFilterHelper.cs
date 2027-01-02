// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using WfsQueryException = Honua.Protocols.Ogc.Classic.Wfs20.Services.Wfs20Handler.WfsQueryException;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal readonly record struct WfsRequestFilters(
    string? CqlFilter = null,
    string? ViewParams = null,
    string? ViewParamsError = null);

internal static class WfsCqlFilterHelper
{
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

    private static string? ReadRequestCqlFilter(HttpContext context)
        => FindNonBlankParameter(context, Wfs20Utilities.ParameterNames.CqlFilter).FirstOrDefault();

    private static (string? Value, string? Error) ReadRequestViewParams(HttpContext context)
    {
        var values = FindNonBlankParameter(context, Wfs20Utilities.ParameterNames.ViewParams);
        return values.Count > 1
            ? (null, "Duplicate VIEWPARAMS parameter is not allowed.")
            : (values.FirstOrDefault(), null);
    }

    private static StringValues FindNonBlankParameter(HttpContext context, string name)
    {
        var formValues = context.Request.HasFormContentType ? FindParameter(context.Request.Form, name) : default;
        return formValues.All(string.IsNullOrWhiteSpace) ? FindParameter(context.Request.Query, name) : formValues;
    }

    private static StringValues FindParameter(IEnumerable<KeyValuePair<string, StringValues>> pairs, string name)
        => pairs.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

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

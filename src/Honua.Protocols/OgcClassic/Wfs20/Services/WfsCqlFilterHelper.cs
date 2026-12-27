// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using WfsQueryException = Honua.Protocols.Ogc.Classic.Wfs20.Services.Wfs20Handler.WfsQueryException;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal static class WfsCqlFilterHelper
{
    private const string HttpContextItemKey = "Honua.Wfs.CqlFilter";
    private const string ViewParamsQueryKey = "viewparams";
    private static readonly AsyncLocal<string?> CurrentCqlFilter = new();
    private static readonly AsyncLocal<string?> CurrentViewParamsValue = new();
    private static readonly AsyncLocal<string?> CurrentViewParamsErrorValue = new();
    private static readonly AsyncLocal<string?> PendingViewParamsValue = new();
    private static readonly AsyncLocal<string?> PendingViewParamsErrorValue = new();
    private static readonly AsyncLocal<bool> HasPendingViewParams = new();

    internal static void SetRequestCqlFilter(HttpContext context, string? cqlFilter)
    {
        if (!string.IsNullOrWhiteSpace(cqlFilter))
        {
            context.Items[HttpContextItemKey] = cqlFilter;
        }
        else
        {
            context.Items.Remove(HttpContextItemKey);
        }
    }

    internal static string? GetRequestCqlFilter(HttpContext context)
    {
        string? cqlFilter = null;
        if (context.Items.TryGetValue(HttpContextItemKey, out var value) && value is string stored)
        {
            cqlFilter = stored;
        }
        else
        {
            foreach (var pair in context.Request.Query)
            {
                if (string.Equals(pair.Key, Wfs20Utilities.ParameterNames.CqlFilter, StringComparison.OrdinalIgnoreCase))
                {
                    cqlFilter = pair.Value.FirstOrDefault();
                    break;
                }
            }
        }

        var (viewParams, viewParamsError) = ReadRequestViewParams(context);
        PendingViewParamsValue.Value = viewParams;
        PendingViewParamsErrorValue.Value = viewParamsError;
        HasPendingViewParams.Value = true;
        return cqlFilter;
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

    internal static string? Current => CurrentCqlFilter.Value;

    internal static string? CurrentViewParams => CurrentViewParamsValue.Value;

    internal static string? CurrentViewParamsError => CurrentViewParamsErrorValue.Value;

    internal static IDisposable BeginScope(string? cqlFilter)
    {
        var previous = CurrentCqlFilter.Value;
        var previousViewParams = CurrentViewParamsValue.Value;
        var previousViewParamsError = CurrentViewParamsErrorValue.Value;
        CurrentCqlFilter.Value = cqlFilter;
        if (HasPendingViewParams.Value)
        {
            CurrentViewParamsValue.Value = PendingViewParamsValue.Value;
            CurrentViewParamsErrorValue.Value = PendingViewParamsErrorValue.Value;
            PendingViewParamsValue.Value = null;
            PendingViewParamsErrorValue.Value = null;
            HasPendingViewParams.Value = false;
        }

        return new ScopeReset(previous, previousViewParams, previousViewParamsError);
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

    private sealed class ScopeReset(string? previous, string? previousViewParams, string? previousViewParamsError) : IDisposable
    {
        public void Dispose()
        {
            CurrentCqlFilter.Value = previous;
            CurrentViewParamsValue.Value = previousViewParams;
            CurrentViewParamsErrorValue.Value = previousViewParamsError;
        }
    }
}

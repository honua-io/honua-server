// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Core.Queries.Filters.OData;

namespace Honua.Core.Queries.Filters;

public sealed class FilterExpressionService : IFilterExpressionService
{
    private readonly IFilterExpressionTranslator _translator;

    public FilterExpressionService(IFilterExpressionTranslator translator)
    {
        _translator = translator ?? throw new ArgumentNullException(nameof(translator));
    }

    public FilterParseResult Parse(FilterLanguage language, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return FilterParseResult.Success(null);
        }

        try
        {
            FilterParserGuard.EnsureFilterTextLength(filter);
            FilterExpression expression = language switch
            {
                FilterLanguage.OData => new ODataFilterParser().Parse(filter),
                FilterLanguage.GeoServicesSql => new GeoServicesSqlParser().Parse(filter),
                FilterLanguage.Cql2Text => new Cql2Parser().Parse(filter),
                FilterLanguage.Cql2Json => new Cql2JsonParser().Parse(filter),
                _ => throw new NotSupportedException($"Unsupported filter language '{language}'.")
            };

            // Each parser bounds the tree it returns; repeating the iterative check at the
            // shared seam keeps that guarantee for any language added to the switch above,
            // so no caller can walk a parsed tree that has not been bounded.
            FilterParserGuard.EnsureExpressionTree(expression);
            return FilterParseResult.Success(expression);
        }
        catch (ArgumentException ex)
        {
            return FilterParseResult.Failure(ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return FilterParseResult.Failure(ex.Message);
        }
    }

    public FilterParseResult ParseOrderExpression(FilterLanguage language, string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return FilterParseResult.Failure("Order expression cannot be empty.");
        }

        try
        {
            FilterParserGuard.EnsureFilterTextLength(expression);
            FilterExpression parsed = language switch
            {
                FilterLanguage.OData => new ODataFilterParser().ParseOrderExpression(expression),
                _ => throw new NotSupportedException($"Unsupported order expression language '{language}'.")
            };

            FilterParserGuard.EnsureExpressionTree(parsed);
            return FilterParseResult.Success(parsed);
        }
        catch (ArgumentException ex)
        {
            return FilterParseResult.Failure(ex.Message);
        }
        catch (NotSupportedException ex)
        {
            return FilterParseResult.Failure(ex.Message);
        }
    }

    public FilterParseResult ParseAndNormalize(FilterLanguage language, string? filter, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var parseResult = Parse(language, filter);
        if (!parseResult.IsSuccess || parseResult.Expression is null)
        {
            return parseResult;
        }
        try
        {
            var normalized = _translator.Normalize(parseResult.Expression, resource);
            return FilterParseResult.Success(normalized);
        }
        catch (ArgumentException ex)
        {
            return FilterParseResult.Failure(ex.Message);
        }
    }

    public FilterExpression Normalize(FilterExpression expression, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return _translator.Normalize(expression, resource);
    }

    public FilterTranslationResult Translate(FilterExpression? expression, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        if (expression == null)
        {
            return FilterTranslationResult.Success(null, null);
        }

        try
        {
            var sqlFilter = _translator.Translate(expression, resource);
            return FilterTranslationResult.Success(expression, sqlFilter);
        }
        catch (ArgumentException ex)
        {
            return FilterTranslationResult.Failure(ex.Message, ex is UnknownFilterFieldException);
        }
        catch (NotSupportedException ex)
        {
            return FilterTranslationResult.Failure(ex.Message);
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Infrastructure.Filtering;

// A caller's GeoServices SQL where clause or layer definition, translated without the layer's hidden
// fields, so a hidden or caller-masked field is refused exactly like an undeclared one.
internal static class GeoServicesWhereClause
{
    internal static GeoServicesWhereTranslation Translate(
        IFilterExpressionService filterExpressionService,
        MetadataV2Object callerResource,
        string whereClause)
    {
        var parseResult = Parse(filterExpressionService, callerResource, whereClause);
        if (!parseResult.IsSuccess)
        {
            return GeoServicesWhereTranslation.Failure(parseResult.ErrorMessage ?? "Invalid filter parameter.");
        }

        var translationResult = filterExpressionService.Translate(
            parseResult.Expression,
            callerResource.WithoutHiddenSchemaFields());
        return translationResult.IsSuccess
            ? new GeoServicesWhereTranslation { IsSuccess = true, SqlFilter = translationResult.SqlFilter }
            : GeoServicesWhereTranslation.Failure(translationResult.ErrorMessage ?? "Invalid filter parameter.");
    }

    // For a caller that combines the clause with other conditions before translating it.
    internal static FilterParseResult Parse(
        IFilterExpressionService filterExpressionService,
        MetadataV2Object callerResource,
        string whereClause)
    {
        var parseResult = filterExpressionService.Parse(FilterLanguage.GeoServicesSql, whereClause);
        return parseResult is { IsSuccess: true, Expression: { } expression }
            && !GeoServicesBooleanExpression.IsBoolean(expression, callerResource)
                ? FilterParseResult.Failure("Invalid where clause.")
                : parseResult;
    }
}

internal readonly record struct GeoServicesWhereTranslation
{
    public bool IsSuccess { get; init; }
    public SqlFragment? SqlFilter { get; init; }
    public string? Error { get; init; }

    internal static GeoServicesWhereTranslation Failure(string error) => new() { IsSuccess = false, Error = error };
}

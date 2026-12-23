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
        var parseResult = filterExpressionService.Parse(FilterLanguage.GeoServicesSql, whereClause);
        if (!parseResult.IsSuccess)
        {
            return GeoServicesWhereTranslation.Failure(parseResult.ErrorMessage ?? "Invalid filter parameter.");
        }

        if (parseResult.Expression is { } expression && IsBareNonBooleanField(expression, callerResource))
        {
            return GeoServicesWhereTranslation.Failure("Invalid where clause.");
        }

        var translationResult = filterExpressionService.Translate(
            parseResult.Expression,
            callerResource.WithoutHiddenSchemaFields());
        return translationResult.IsSuccess
            ? new GeoServicesWhereTranslation { IsSuccess = true, SqlFilter = translationResult.SqlFilter }
            : GeoServicesWhereTranslation.Failure(translationResult.ErrorMessage ?? "Invalid filter parameter.");
    }

    // The parser already refuses every other non-boolean expression, but it cannot know a field's type.
    private static bool IsBareNonBooleanField(FilterExpression expression, MetadataV2Object callerResource)
        => expression switch
        {
            UnaryExpression { Operator: UnaryOperator.Not } negation => IsBareNonBooleanField(negation.Operand, callerResource),
            PropertyReference field => callerResource.FindVisibleSchemaField(field.PropertyName)?.Type != MetadataV2FieldType.Boolean,
            _ => false
        };
}

internal readonly record struct GeoServicesWhereTranslation
{
    public bool IsSuccess { get; init; }
    public SqlFragment? SqlFilter { get; init; }
    public string? Error { get; init; }

    internal static GeoServicesWhereTranslation Failure(string error) => new() { IsSuccess = false, Error = error };
}

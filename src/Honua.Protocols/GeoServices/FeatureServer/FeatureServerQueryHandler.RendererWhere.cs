// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerQueryHandler
{
    public readonly record struct RendererClassification(JsonElement Definition, string? Where);

    private sealed record FilteredLayer(QueryLayerContext Context, RendererFilter Filter);

    // The where parameter limits the classification to matching features, with the
    // same parsing and hidden-field rules as the layer query.
    private readonly record struct RendererFilter(string? Where, SqlFragment? SqlFilter);

    private (RendererFilter Filter, IResult? Error) TranslateRendererWhere(
        string? where,
        MetadataV2Object resource,
        HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(where))
        {
            return (default, null);
        }

        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        var validation = queryValidator.ValidateWhereClause(where);
        if (!validation.IsValid)
        {
            return (default, InvalidWhere(context, validation.ErrorMessage));
        }

        var parseResult = _filterExpressionService.Parse(FilterLanguage.GeoServicesSql, where);
        if (!parseResult.IsSuccess)
        {
            return (default, InvalidWhere(context, parseResult.ErrorMessage));
        }

        var expression = parseResult.Expression;
        if (expression is null || IsNoOpFilterExpression(expression))
        {
            return (default, null);
        }

        if (!FilterExpressionHelpers.IsBooleanFilterExpression(expression))
        {
            return (default, InvalidWhere(context, "Invalid where clause."));
        }

        var translation = _filterExpressionService.Translate(expression, resource.WithoutHiddenSchemaFields());
        return translation.IsSuccess
            ? (new RendererFilter(where, translation.SqlFilter), null)
            : (default, InvalidWhere(context, translation.ErrorMessage));
    }

    private static IResult InvalidWhere(HttpContext context, string? message)
        => StandardErrorHelpers.CreateBadRequest(context,
            ErrorMessages.Validation.InvalidParameter,
            [message ?? "Invalid filter syntax."]);
}

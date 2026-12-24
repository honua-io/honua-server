// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const string InvalidWhereClause = "Invalid where clause";

    // objectIds together with where or geometry select the rows that satisfy every filter, as query
    // does. The requested ids narrow the filter query itself, so its limit counts only those rows.
    private sealed record DeleteFilter(IReadOnlyDictionary<string, StringValues> Values)
    {
        public ImmutableArray<long>? RequestedIds { get; init; }

        public string? Error { get; init; }

        public static DeleteFilter From(IReadOnlyDictionary<string, StringValues> values, ApplyEditsRequest request)
        {
            var filter = new DeleteFilter(values);
            var hasFilter = !string.IsNullOrWhiteSpace(GetValueString(values, "where")) ||
                !string.IsNullOrWhiteSpace(GetValueString(values, "geometry"));
            if (!hasFilter || request.Deletes is not { Length: > 0 } requested)
            {
                return filter;
            }

            if (request.UseGlobalIds == true)
            {
                return filter with { Error = "useGlobalIds cannot be combined with where or geometry; pass objectIds." };
            }

            var ids = requested.Select(ParseObjectId).ToArray();
            return ids.Any(static id => id is null)
                ? filter with { Error = "objectIds must be integers when combined with where or geometry." }
                : filter with { RequestedIds = [.. ids.Select(static id => id!.Value)] };
        }

        // The query with the where clause and any requested ids applied as its SQL filter.
        public (FeatureQuery Query, IResult? Error) Narrow(HttpContext context, MetadataV2Object resource, FeatureQuery query)
        {
            var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
            var whereClause = GetValueString(Values, "where");
            var parsed = string.IsNullOrWhiteSpace(whereClause)
                ? null
                : GeoServicesWhereClause.Parse(filterService, resource, whereClause);
            if (parsed is { IsSuccess: false })
            {
                return (query, InvalidWhere(context, parsed.ErrorMessage));
            }

            var (expression, restricted) = RestrictToRequestedIds(resource, parsed?.Expression, query);
            if (expression is null)
            {
                return (restricted, null);
            }

            var translated = filterService.Translate(expression, resource.WithoutHiddenSchemaFields());
            return translated.IsSuccess
                ? (restricted with { SqlFilter = translated.SqlFilter }, null)
                : (query, InvalidWhere(context, translated.ErrorMessage));
        }

        private (FilterExpression? Expression, FeatureQuery Query) RestrictToRequestedIds(
            MetadataV2Object resource,
            FilterExpression? expression,
            FeatureQuery query)
        {
            if (RequestedIds is not { } requestedIds)
            {
                return (expression, query);
            }

            if (!FeatureServerQueryHandler.TryCreateObjectIdsExpression(resource, requestedIds, out var idsExpression))
            {
                return (expression, query with { ObjectIds = requestedIds });
            }

            return expression is null
                ? (idsExpression, query)
                : (new BinaryExpression(expression, BinaryOperator.And, idsExpression), query);
        }

        private static IResult InvalidWhere(HttpContext context, string? message)
            => StandardErrorHelpers.CreateBadRequest(context, InvalidWhereClause, [message ?? "Invalid filter syntax."]);

        private static long? ParseObjectId(object? id) => id switch
        {
            long value => value,
            int value => value,
            JsonElement { ValueKind: JsonValueKind.Number } element when element.TryGetInt64(out var value) => value,
            _ when long.TryParse(Convert.ToString(id, CultureInfo.InvariantCulture), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var value) => value,
            _ => null,
        };
    }
}

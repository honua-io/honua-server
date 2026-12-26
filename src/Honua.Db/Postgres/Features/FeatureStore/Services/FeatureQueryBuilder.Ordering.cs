// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureQueryBuilder
{
    private static void AppendOrderByClause(StringBuilder sql, FeatureQuery query, ref int paramIndex, List<object> parameters)
    {
        if (query.SpatialFilter.HasValue &&
            query.SpatialFilter.Value.SpatialRelationship == SpatialRelationship.NearestNeighbor)
        {
            return;
        }

        var (orderClauses, nextParamIndex) = BuildCallerOrderTerms(query.OrderBy, paramIndex, parameters);
        paramIndex = nextParamIndex;

        // Any server-side page needs deterministic order when the caller did not
        // provide one, otherwise first pages can drift between executions.
        if (RequiresStablePageOrder(query) && !HasObjectIdOrdering(query.OrderBy))
        {
            orderClauses.Add($"{DatabaseSchema.ObjectIdColumn} ASC");
        }

        if (orderClauses.Count > 0)
        {
            sql.Append(" ORDER BY ");
            sql.Append(string.Join(", ", orderClauses));
        }
    }

    // Each caller clause as a typed sort term with its direction and null placement.
    internal static (List<string> Terms, int NextParamIndex) BuildCallerOrderTerms(
        ImmutableArray<OrderByClause>? orderBy,
        int firstParamIndex,
        List<object> parameters)
    {
        var paramIndex = firstParamIndex;
        var terms = new List<string>();
        foreach (var clause in orderBy is { IsDefaultOrEmpty: false } clauses ? clauses : [])
        {
            var fieldSql = MapOrderByField(clause, ref paramIndex, parameters);
            var direction = clause.Ascending ? "ASC" : "DESC";
            terms.Add($"{fieldSql} {direction}{GetNullOrderingSuffix(clause.NullOrdering)}");
        }

        return (terms, paramIndex);
    }

    private static void AppendDistinctOrderByClause(
        StringBuilder sql,
        FeatureQuery query,
        ref int paramIndex,
        List<object> parameters)
    {
        if (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty)
        {
            sql.Append(" ORDER BY attributes");
            return;
        }

        var orderBy = query.OrderBy.Value;
        var orderClauses = new List<string>(orderBy.Length);
        foreach (var order in orderBy)
        {
            var fieldLower = order.Field.ToLowerInvariant();
            string expression;
            if (fieldLower is DatabaseSchema.ObjectIdColumn or DatabaseSchema.ObjectIdColumnAlt)
            {
                expression = DatabaseSchema.ObjectIdColumn;
            }
            else
            {
                if (!IsValidJsonAttributeKey(order.Field))
                {
                    throw new ArgumentException($"Invalid field name for ordering: {order.Field}");
                }

                var fieldParamIndex = paramIndex++;
                parameters.Add(order.Field);
                expression = $"NULLIF(attributes::jsonb ->> ${fieldParamIndex}::text, '')";
                expression = order.FieldType switch
                {
                    MetadataV2FieldType.Integer => $"{expression}::integer",
                    MetadataV2FieldType.BigInteger => $"{expression}::bigint",
                    MetadataV2FieldType.Float => $"{expression}::real",
                    MetadataV2FieldType.Double => $"{expression}::double precision",
                    MetadataV2FieldType.Decimal => $"{expression}::numeric",
                    MetadataV2FieldType.TimestampOffset => ExactTemporalSql.Timestamp(expression),
                    MetadataV2FieldType.Boolean => $"{expression}::boolean",
                    MetadataV2FieldType.DateTime => BuildEpochAwareOrderByCast(expression, "timestamptz"),
                    MetadataV2FieldType.Date => BuildEpochAwareOrderByCast(expression, "date"),
                    MetadataV2FieldType.Time => ExactTemporalSql.Time(expression),
                    MetadataV2FieldType.Uuid => $"{expression}::uuid",
                    _ => expression
                };
            }

            orderClauses.Add($"{expression} {(order.Ascending ? "ASC" : "DESC")}{GetNullOrderingSuffix(order.NullOrdering)}");
        }

        // Keep ties deterministic without changing the requested primary ordering.
        orderClauses.Add("attributes ASC");
        sql.Append(" ORDER BY ").Append(string.Join(", ", orderClauses));
    }

    // Explicit null placement requested by the protocol adapter (e.g. OData v4
    // $orderby mandates nulls first ascending / nulls last descending, the inverse of
    // the PostgreSQL defaults). NullOrdering.Default emits no qualifier so every other
    // protocol keeps the provider's native placement.
    internal static string GetNullOrderingSuffix(NullOrdering nullOrdering)
        => nullOrdering switch
        {
            NullOrdering.NullsFirst => " NULLS FIRST",
            NullOrdering.NullsLast => " NULLS LAST",
            _ => string.Empty
        };

    // Any server-side page (Limit or Offset) needs a stable tiebreaker order so the same
    // rows are not skipped or duplicated across pages. A first page with a LIKE filter is no
    // exception: when Limit is set but no ORDER BY is appended the database returns an arbitrary
    // heap/plan order, while the next page (which injects ORDER BY objectid because it has an
    // Offset) is drawn from a different ordering, silently skipping and duplicating rows across
    // the page boundary. Mirrors the sibling MySQL provider, which has no LIKE carve-out.
    private static bool RequiresStablePageOrder(FeatureQuery query)
        => query.Offset.HasValue ||
           query.SpatialFilter.HasValue ||
           query.Limit.HasValue ||
           query.AfterFeatureId.HasValue;

    internal static string InCodePointOrder(string textExpression) => $"({textExpression})::text COLLATE \"C\"";

    private static bool HasObjectIdOrdering(ImmutableArray<OrderByClause>? orderByClauses)
    {
        if (!orderByClauses.HasValue || orderByClauses.Value.IsDefaultOrEmpty)
        {
            return false;
        }

        foreach (var orderBy in orderByClauses.Value)
        {
            var fieldLower = orderBy.Field.ToLowerInvariant();
            if (fieldLower is DatabaseSchema.ObjectIdColumn or DatabaseSchema.ObjectIdColumnAlt ||
                fieldLower is DatabaseSchema.IdColumn && !orderBy.FieldType.HasValue)
            {
                return true;
            }
        }

        return false;
    }

    private static string MapOrderByField(OrderByClause orderBy, ref int paramIndex, List<object> parameters)
    {
        var fieldName = orderBy.Field;

        // ORDER BY resolves either to a fixed system column (matched against constants
        // below, never interpolated from the request) or to an attributes-jsonb accessor
        // whose key BuildAttributeValueExpression binds as a parameter. Both roles are
        // jsonb-key/constant shaped rather than identifier shaped, so the projection's
        // predicate applies here too — otherwise `sortby=eo:cloud_cover`, which the OGC
        // adapter accepts and resolves against the declared schema, turned into an
        // unhandled ArgumentException (HTTP 500) instead of an ordered page.
        if (!IsValidJsonAttributeKey(fieldName))
        {
            throw new ArgumentException($"Invalid field name for ordering: {fieldName}");
        }

        var fieldLower = fieldName.ToLowerInvariant();

        if (fieldLower is DatabaseSchema.ObjectIdColumn or DatabaseSchema.ObjectIdColumnAlt)
        {
            return DatabaseSchema.ObjectIdColumn;
        }

        // A field type marks a declared schema field, whose value is an attribute even when it shares
        // its name with a row column.
        if (!orderBy.FieldType.HasValue)
        {
            return fieldLower switch
            {
                DatabaseSchema.IdColumn => DatabaseSchema.ObjectIdColumn,
                "created_at" or "updated_at" => fieldLower,
                DatabaseSchema.LayerIdColumnAlt or DatabaseSchema.LayerIdColumn => DatabaseSchema.LayerIdColumn,
                _ => BuildAttributeValueExpression(fieldName, ref paramIndex, parameters)
            };
        }

        var attributeValue = BuildAttributeValueExpression(fieldName, ref paramIndex, parameters);

        return orderBy.FieldType.Value switch
        {
            MetadataV2FieldType.Integer => $"NULLIF({attributeValue}, '')::integer",
            MetadataV2FieldType.BigInteger => $"NULLIF({attributeValue}, '')::bigint",
            MetadataV2FieldType.Float => $"NULLIF({attributeValue}, '')::real",
            MetadataV2FieldType.Double => $"NULLIF({attributeValue}, '')::double precision",
            MetadataV2FieldType.Decimal => $"NULLIF({attributeValue}, '')::numeric",
            MetadataV2FieldType.TimestampOffset => ExactTemporalSql.Timestamp($"NULLIF({attributeValue}, '')"),
            MetadataV2FieldType.Boolean => $"NULLIF({attributeValue}, '')::boolean",
            MetadataV2FieldType.DateTime => BuildEpochAwareOrderByCast(attributeValue, "timestamptz"),
            MetadataV2FieldType.Date => BuildEpochAwareOrderByCast(attributeValue, "date"),
            MetadataV2FieldType.Time => ExactTemporalSql.Time($"NULLIF({attributeValue}, '')"),
            MetadataV2FieldType.Uuid => $"NULLIF({attributeValue}, '')::uuid",
            MetadataV2FieldType.String => orderBy.ByCodePoint ? InCodePointOrder(attributeValue) : attributeValue,
            _ => attributeValue
        };
    }

    // A date/datetime attribute stored in JSONB may be ISO-8601 text (seeded rows) or
    // epoch-milliseconds rendered as text (GSR applyEdits). A bare ::timestamptz/::date
    // cast on epoch-ms text raises SQLSTATE 22008 (HTTP 500) — the same hazard the
    // CQL2 filter translator already guards via BuildEpochAwareTemporalCast. Detect the
    // numeric form and convert via to_timestamp; otherwise cast the ISO text.
    private static string BuildEpochAwareOrderByCast(string attributeValue, string castType)
    {
        var nullSafe = $"NULLIF({attributeValue}, '')";
        var timestamp = $"CASE WHEN {nullSafe} ~ '^-?[0-9]+$' " +
                        $"THEN to_timestamp({nullSafe}::double precision / 1000.0) " +
                        $"ELSE {nullSafe}::timestamptz END";
        return castType == "timestamptz" ? timestamp : $"({timestamp})::{castType}";
    }
}

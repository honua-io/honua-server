// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    public Task<QueryResult<Feature>> QueryRelatedAsync(int layerId, RelatedQuery query, CancellationToken cancellationToken)
        => QueryRelatedAsync(
            layerId,
            query,
            originEnforcedFilter: null,
            relatedEnforcedFilter: null,
            relatedEnforcedMaskedFields: ImmutableArray<string>.Empty,
            cancellationToken);

    public async Task<QueryResult<Feature>> QueryRelatedAsync(
        int layerId,
        RelatedQuery query,
        SqlFragment? originEnforcedFilter,
        SqlFragment? relatedEnforcedFilter,
        ImmutableArray<string> relatedEnforcedMaskedFields,
        CancellationToken cancellationToken)
    {
        if (query.ObjectIds.Length == 0)
        {
            return QueryResult<Feature>.Empty();
        }

        var relatedLayerId = ResolveRelatedLayerId(query);
        var originForeignKeyField = ResolveOriginForeignKeyField(query);
        var destinationForeignKeyField = ResolveDestinationForeignKeyField(query);

        if (!FeatureQueryBuilder.IsValidFieldName(originForeignKeyField))
        {
            throw new ArgumentException($"Invalid relationship field: {originForeignKeyField}");
        }

        if (!FeatureQueryBuilder.IsValidFieldName(destinationForeignKeyField))
        {
            throw new ArgumentException($"Invalid relationship field: {destinationForeignKeyField}");
        }

        FeatureQuerySecurity.Validate(new FeatureQuery
        {
            Where = query.Where,
            SqlFilter = query.SqlFilter,
            OutFields = query.OutFields,
            EnforcedMaskedFields = relatedEnforcedMaskedFields
        });

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Map each distinct origin foreign-key value back to the origin object id(s)
        // that carry it. The foreign-key value is the origin's OriginForeignKeyField,
        // which is NOT necessarily its object id, so grouping by the destination key
        // value alone would only resolve records when the foreign key happens to be
        // the object-id column. Stamping each related row with its origin object id
        // lets callers group correctly for any origin object id magnitude.
        var originObjectIdsByForeignKey = await GetOriginForeignKeyValuesAsync(
            connection,
            layerId,
            query,
            originForeignKeyField,
            originEnforcedFilter,
            cancellationToken).ConfigureAwait(false);
        if (originObjectIdsByForeignKey.Count == 0)
        {
            return QueryResult<Feature>.Empty();
        }

        var foreignKeyValues = originObjectIdsByForeignKey.Keys.ToList();

        // When the destination key IS the object-id column (a child-to-parent relate), match
        // the objectid column, as GetOriginForeignKeyValuesAsync does for the origin side:
        // the object id is injected into attributes only at read time, so
        // attributes->>'objectid' is NULL for stored rows and would match nothing.
        var destinationKeyIsObjectId = IsObjectIdField(destinationForeignKeyField);
        var destinationObjectIds = destinationKeyIsObjectId ? ToObjectIds(foreignKeyValues) : Array.Empty<long>();
        if (destinationKeyIsObjectId && destinationObjectIds.Length == 0)
        {
            return QueryResult<Feature>.Empty();
        }

        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());

        var sql = new StringBuilder();
        sql.Append("SELECT objectid, ")
            .Append(geometrySelect)
            .Append(", attributes FROM ")
            .Append(_tableName)
            .Append(" WHERE layer_id = $1")
            .Append(destinationKeyIsObjectId
                ? " AND objectid = ANY($2)"
                : $" AND {DatabaseSchema.AttributesColumn}->> $2 = ANY($3)");

        var parameters = destinationKeyIsObjectId
            ? new List<object> { relatedLayerId, destinationObjectIds }
            : new List<object> { relatedLayerId, destinationForeignKeyField, foreignKeyValues.ToArray() };

        var paramIndex = parameters.Count + 1;

        // The related layer's permanent filter is enforced first, independently of
        // any caller-supplied filter, mirroring EnforcedSqlFilter in AppendWhereClause.
        if (relatedEnforcedFilter != null)
        {
            var enforcedSql = FeatureQueryBuilder.ConvertNamedParametersToPositional(relatedEnforcedFilter.Sql, ref paramIndex);
            sql.Append(CultureInfo.InvariantCulture, $" AND ({enforcedSql})");

            foreach (var param in relatedEnforcedFilter.Parameters)
            {
                parameters.Add(param ?? DBNull.Value);
            }
        }

        if (query.SqlFilter != null)
        {
            var sqlFragment = query.SqlFilter;
            var convertedSql = FeatureQueryBuilder.ConvertNamedParametersToPositional(sqlFragment.Sql, ref paramIndex);
            sql.Append(CultureInfo.InvariantCulture, $" AND ({convertedSql})");

            foreach (var param in sqlFragment.Parameters)
            {
                parameters.Add(param ?? DBNull.Value);
            }
        }
        else if (!string.IsNullOrWhiteSpace(query.Where))
        {
            var parameterizedClause = FeatureQueryBuilder.ParseAndParameterizeWhereClause(query.Where.Trim(), ref paramIndex, parameters);
            sql.Append(CultureInfo.InvariantCulture, $" AND ({parameterizedClause})");
        }

        var (orderBy, nextParamIndex) = BuildRelatedOrderBy(query, paramIndex, parameters);
        paramIndex = nextParamIndex;
        sql.Append(" ORDER BY ").Append(orderBy);

        if (query.Limit is int pageLimit && pageLimit > 0)
        {
            sql.Append(CultureInfo.InvariantCulture, $" LIMIT ${paramIndex++}");
            parameters.Add(RelatedQuery.ProbeLimit(pageLimit)!.Value);
        }

        if (query.Offset.HasValue && query.Offset.Value > 0)
        {
            sql.Append(CultureInfo.InvariantCulture, $" OFFSET ${paramIndex}");
            parameters.Add(query.Offset.Value);
        }

        await using var command = CreateSafeCommand(connection, sql.ToString());
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter);
        }
        ApplyCommandTimeout(command, _queryTimeoutSeconds);

        var features = new List<Feature>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var maskedFieldSet = relatedEnforcedMaskedFields.IsDefaultOrEmpty
            ? null
            : new HashSet<string>(relatedEnforcedMaskedFields, StringComparer.OrdinalIgnoreCase);

        var rowContext = new FeatureRowReadContext { AttributesReader = new FeatureAttributeReadContext() };
        while (await reader.ReadAsync(cancellationToken))
        {
            var feature = ReadFeature(reader, rowContext);

            // Resolve the origin object id(s) this related row belongs to BEFORE field
            // filtering so the destination key is still available, then re-stamp the
            // (possibly filtered) feature so grouping can bucket by origin object id.
            // The read path injects the object id under the canonical key, whichever spelling
            // the relationship uses.
            var destinationKeyAttribute = destinationKeyIsObjectId
                ? DatabaseSchema.ObjectIdColumn
                : destinationForeignKeyField;

            long[]? originObjectIds = null;
            if (feature.Attributes.TryGetValue(destinationKeyAttribute, out var destinationKeyValue) &&
                TryNormalizeForeignKeyValue(destinationKeyValue, out var normalizedKey) &&
                originObjectIdsByForeignKey.TryGetValue(normalizedKey, out var matchedOriginIds))
            {
                originObjectIds = matchedOriginIds.ToArray();
            }

            if (query.OutFields.HasValue && !query.OutFields.Value.IsDefaultOrEmpty)
            {
                feature = FilterFeatureFields(feature, query.OutFields.Value);
            }

            if (originObjectIds is { Length: > 0 })
            {
                feature = feature with
                {
                    Attributes = feature.Attributes.SetItem(
                        RelatedQuery.OriginObjectIdsAttribute,
                        originObjectIds)
                };
            }

            if (maskedFieldSet is not null)
            {
                feature = feature with
                {
                    Attributes = feature.Attributes.RemoveRange(feature.Attributes.Keys.Where(maskedFieldSet.Contains))
                };
            }

            features.Add(feature);
        }

        return RelatedQuery.ApplyProbeWindow(query.Limit, features);
    }

    // Caller order first, typed by the declared field, then objectid so pages never overlap.
    private static (string OrderBy, int NextParamIndex) BuildRelatedOrderBy(RelatedQuery query, int firstParamIndex, List<object> parameters)
    {
        var paramIndex = firstParamIndex;
        var terms = new List<string>();
        foreach (var clause in query.OrderBy ?? [])
        {
            var expression = FeatureQueryBuilder.MapOrderByField(clause, ref paramIndex, parameters);
            terms.Add($"{expression} {(clause.Ascending ? "ASC" : "DESC")}{FeatureQueryBuilder.GetNullOrderingSuffix(clause.NullOrdering)}");
        }

        terms.Add(DatabaseSchema.ObjectIdColumn);
        return (string.Join(", ", terms), paramIndex);
    }

    private async Task<Dictionary<string, List<long>>> GetOriginForeignKeyValuesAsync(
        NpgsqlConnection connection,
        int layerId,
        RelatedQuery query,
        string originForeignKeyField,
        SqlFragment? originEnforcedFilter,
        CancellationToken cancellationToken)
    {
        // Return the foreign-key value alongside the origin object id so callers can
        // map related rows back to their origin object id. Do NOT collapse with
        // DISTINCT — distinct object ids can share a foreign-key value (and the same
        // related rows then belong to each of them).
        //
        // When the origin foreign key IS the object-id column, source the value from the
        // objectid column itself rather than the attributes JSON. The objectid is the
        // canonical primary key column and is injected into a feature's attributes only
        // at read time; rows added via the edit API (which assigns the objectid) do not
        // carry it in the attributes JSON, so attributes->>'objectid' would be NULL for
        // them and their related records would not resolve. Reading the column keeps
        // object-id-keyed relationships working for any origin object id, including the
        // high auto-assigned ids produced by addFeatures.
        var originKeyIsObjectId = IsObjectIdField(originForeignKeyField);

        var fkValueExpression = originKeyIsObjectId
            ? "objectid::text"
            : $"{DatabaseSchema.AttributesColumn}->> $3";

        var sql = $@"
            SELECT objectid, {fkValueExpression} AS fk_value
            FROM {_tableName}
            WHERE layer_id = $1 AND objectid = ANY($2)
              AND {fkValueExpression} IS NOT NULL";

        // Enforce the origin layer's permanent (row-visibility) filter so hidden
        // origin rows do not resolve foreign keys into the related layer.
        var enforcedParameters = new List<object>();
        if (originEnforcedFilter != null)
        {
            var paramIndex = originKeyIsObjectId ? 3 : 4;
            var enforcedSql = FeatureQueryBuilder.ConvertNamedParametersToPositional(originEnforcedFilter.Sql, ref paramIndex);
            sql += FormattableString.Invariant($" AND ({enforcedSql})");

            foreach (var param in originEnforcedFilter.Parameters)
            {
                enforcedParameters.Add(param ?? DBNull.Value);
            }
        }

        await using var command = CreateSafeCommand(connection, sql);
        command.Parameters.AddWithValue(layerId);
        command.Parameters.AddWithValue(query.ObjectIds);
        if (!originKeyIsObjectId)
        {
            command.Parameters.AddWithValue(originForeignKeyField);
        }

        foreach (var parameter in enforcedParameters)
        {
            command.Parameters.AddWithValue(parameter);
        }

        ApplyCommandTimeout(command, _queryTimeoutSeconds);

        var map = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.IsDBNull(1))
            {
                continue;
            }

            var value = reader.GetString(1);
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            var objectId = reader.GetInt64(0);
            if (!map.TryGetValue(value, out var objectIds))
            {
                objectIds = [];
                map[value] = objectIds;
            }

            objectIds.Add(objectId);
        }

        return map;
    }

    private static bool IsObjectIdField(string field)
        => field.Equals(DatabaseSchema.ObjectIdColumn, StringComparison.OrdinalIgnoreCase) ||
           field.Equals(DatabaseSchema.ObjectIdColumnAlt, StringComparison.OrdinalIgnoreCase);

    private static long[] ToObjectIds(List<string> foreignKeyValues)
    {
        return
        [
            .. foreignKeyValues
                .Select(value => (
                    Accepted: long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var objectId)
                        && objectId.ToString(CultureInfo.InvariantCulture) == value,
                    ObjectId: objectId))
                .Where(parsed => parsed.Accepted)
                .Select(parsed => parsed.ObjectId),
        ];
    }

    private static bool TryNormalizeForeignKeyValue(object? value, out string normalized)
    {
        switch (value)
        {
            case null:
                normalized = string.Empty;
                return false;
            case string s:
                normalized = s;
                return !string.IsNullOrEmpty(s);
            case long l:
                normalized = l.ToString(CultureInfo.InvariantCulture);
                return true;
            case int i:
                normalized = i.ToString(CultureInfo.InvariantCulture);
                return true;
            case short sh:
                normalized = sh.ToString(CultureInfo.InvariantCulture);
                return true;
            case byte b:
                normalized = b.ToString(CultureInfo.InvariantCulture);
                return true;
            case IFormattable formattable:
                normalized = formattable.ToString(null, CultureInfo.InvariantCulture);
                return !string.IsNullOrEmpty(normalized);
            default:
                normalized = value.ToString() ?? string.Empty;
                return !string.IsNullOrEmpty(normalized);
        }
    }

    private static int ResolveRelatedLayerId(RelatedQuery query)
    {
        if (query.RelatedLayerId is int relatedLayerId)
        {
            return relatedLayerId;
        }

        throw new ArgumentException("Related layer id is required.");
    }

    private static string ResolveOriginForeignKeyField(RelatedQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.OriginForeignKeyField))
        {
            return query.OriginForeignKeyField;
        }

        throw new ArgumentException("Origin relationship field is required.");
    }

    private static string ResolveDestinationForeignKeyField(RelatedQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.DestinationForeignKeyField))
        {
            return query.DestinationForeignKeyField;
        }

        throw new ArgumentException("Destination relationship field is required.");
    }
}

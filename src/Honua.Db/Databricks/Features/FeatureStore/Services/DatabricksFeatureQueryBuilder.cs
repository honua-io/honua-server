// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Db.Databricks.Features.Infrastructure;
using Honua.Db.Databricks.Queries.Filters;

namespace Honua.Db.Databricks.Features.FeatureStore.Services;

internal static class DatabricksFeatureQueryBuilder
{
    private const string GeometryHexAlias = "__honua_geom_hex";
    private const string IdAlias = "__honua_id";
    private static readonly DatabricksSqlDialect Dialect = DatabricksSqlDialect.Instance;

    public static DatabricksSqlStatement BuildSelect(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        query = PrepareSupportedQuery(mapping, query);
        GuardUnsupportedOutputSrid(mapping, query);

        var parameters = new List<DatabricksSqlParameter>();
        var sql = new StringBuilder("SELECT ");

        sql.Append(Dialect.QuoteIdentifier(mapping.PrimaryKeyColumn)).Append(" AS ").Append(IdAlias);
        sql.Append(", hex(st_asbinary(").Append(Dialect.QuoteIdentifier(mapping.GeometryColumn)).Append(")) AS ").Append(GeometryHexAlias);

        foreach (var column in ResolveAttributeColumns(mapping, query))
        {
            sql.Append(", ").Append(Dialect.QuoteIdentifier(column));
        }

        sql.Append(" FROM ").Append(mapping.QualifiedTable());
        AppendWhere(sql, mapping, query, parameters);
        AppendOrderBy(sql, mapping, query);
        AppendPaging(sql, query);

        return new DatabricksSqlStatement(sql.ToString(), parameters);
    }

    public static DatabricksSqlStatement BuildCount(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        query = PrepareSupportedQuery(mapping, query);

        var parameters = new List<DatabricksSqlParameter>();
        var sql = new StringBuilder("SELECT COUNT(*) AS __honua_count FROM ");
        sql.Append(mapping.QualifiedTable());
        AppendWhere(sql, mapping, query, parameters);

        return new DatabricksSqlStatement(sql.ToString(), parameters);
    }

    public static DatabricksSqlStatement BuildExtent(DatabricksLayerMapping mapping, FeatureQuery? query)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        var effectiveQuery = PrepareSupportedQuery(mapping, query ?? default);
        GuardUnsupportedOutputSrid(mapping, effectiveQuery);

        var parameters = new List<DatabricksSqlParameter>();
        var geom = Dialect.QuoteIdentifier(mapping.GeometryColumn);
        var sql = new StringBuilder("SELECT ");
        sql.Append("MIN(st_xmin(").Append(geom).Append(")) AS __honua_minx, ");
        sql.Append("MIN(st_ymin(").Append(geom).Append(")) AS __honua_miny, ");
        sql.Append("MAX(st_xmax(").Append(geom).Append(")) AS __honua_maxx, ");
        sql.Append("MAX(st_ymax(").Append(geom).Append(")) AS __honua_maxy");
        sql.Append(" FROM ").Append(mapping.QualifiedTable());
        AppendWhere(sql, mapping, effectiveQuery, parameters);

        return new DatabricksSqlStatement(sql.ToString(), parameters);
    }

    public static DatabricksSqlStatement BuildObjectIds(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        query = PrepareSupportedQuery(mapping, query);

        var parameters = new List<DatabricksSqlParameter>();
        var sql = new StringBuilder("SELECT ");
        sql.Append(Dialect.QuoteIdentifier(mapping.PrimaryKeyColumn)).Append(" AS ").Append(IdAlias);
        sql.Append(" FROM ").Append(mapping.QualifiedTable());
        AppendWhere(sql, mapping, query, parameters);
        AppendOrderBy(sql, mapping, query);
        AppendPaging(sql, query);

        return new DatabricksSqlStatement(sql.ToString(), parameters);
    }

    public static string GeometryHexColumn => GeometryHexAlias;

    public static string IdColumn => IdAlias;

    private static IReadOnlyList<string> ResolveAttributeColumns(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        if (query.ExcludeAttributes)
        {
            return [];
        }

        // Null/default OutFields projects every column. An explicit empty array projects
        // none. Length throws on a default ImmutableArray, so test IsDefault first.
        if (!query.OutFields.HasValue || query.OutFields.Value.IsDefault)
        {
            return mapping.AttributeColumns;
        }

        var outFields = query.OutFields.Value;
        if (outFields.IsEmpty)
        {
            return [];
        }

        // Only project configured attribute columns; ignore the primary key and
        // geometry (already projected) and anything not declared in the mapping.
        var requested = new List<string>(outFields.Length);
        foreach (var field in outFields)
        {
            if (field == "*")
            {
                return mapping.AttributeColumns;
            }

            foreach (var column in mapping.AttributeColumns.Where(column =>
                column.Equals(field, StringComparison.OrdinalIgnoreCase) && !requested.Contains(column)))
            {
                requested.Add(column);
            }
        }

        return requested;
    }

    private static void AppendWhere(
        StringBuilder sql,
        DatabricksLayerMapping mapping,
        FeatureQuery query,
        List<DatabricksSqlParameter> parameters)
    {
        var predicates = new List<string>();
        if (query.TextSearch is { } search)
        {
            predicates.Add(FeatureTextSearchSql.Build(
                search,
                field => Dialect.QuoteIdentifier(ResolveTextSearchField(mapping, field)),
                text =>
                {
                    var name = "search" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                    parameters.Add(new DatabricksSqlParameter(name, text, "STRING"));
                    return ":" + name;
                },
                (column, value) => $"INSTR({column}, {value})"));
        }

        var attributePredicate = TranslateWhere(mapping, query, parameters);
        if (attributePredicate is not null)
        {
            predicates.Add($"({attributePredicate})");
        }

        if (query.ObjectIds is { Length: > 0 } objectIds)
        {
            const int maxObjectIdParameters = 16_000;
            if (objectIds.Length > maxObjectIdParameters || parameters.Count + objectIds.Length > maxObjectIdParameters)
            {
                throw new NotSupportedException(
                    $"The object id list of {objectIds.Length.ToString(CultureInfo.InvariantCulture)} values exceeds Databricks' parameter limit of {maxObjectIdParameters.ToString(CultureInfo.InvariantCulture)}.");
            }

            var markers = new List<string>(objectIds.Length);
            for (var i = 0; i < objectIds.Length; i++)
            {
                var name = $"oid{i}";
                markers.Add(":" + name);
                parameters.Add(new DatabricksSqlParameter(name, objectIds[i].ToString(CultureInfo.InvariantCulture), "BIGINT"));
            }

            predicates.Add($"{Dialect.QuoteIdentifier(mapping.PrimaryKeyColumn)} IN ({string.Join(", ", markers)})");
        }

        if (query.AfterFeatureId is { } afterFeatureId)
        {
            parameters.Add(new DatabricksSqlParameter("after_id", afterFeatureId.ToString(CultureInfo.InvariantCulture), "BIGINT"));
            predicates.Add($"{Dialect.QuoteIdentifier(mapping.PrimaryKeyColumn)} > :after_id");
        }

        if (query.SpatialFilter is { } spatial)
        {
            if (spatial.IsSimpleEnvelope
                && spatial.EnvelopeMinX is double minX
                && spatial.EnvelopeMinY is double minY
                && spatial.EnvelopeMaxX is double maxX
                && spatial.EnvelopeMaxY is double maxY)
            {
                if (!double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(maxX) || !double.IsFinite(maxY))
                {
                    throw new ArgumentException("Envelope coordinates must be finite numbers.");
                }

                var filterSrid = spatial.Srid.GetValueOrDefault();
                var srid = filterSrid > 0 ? filterSrid : mapping.Srid;
                var feature = Dialect.QuoteIdentifier(mapping.GeometryColumn);
                var filter =
                    $"st_geomfromtext('POLYGON(({F(minX)} {F(minY)}, {F(maxX)} {F(minY)}, {F(maxX)} {F(maxY)}, {F(minX)} {F(maxY)}, {F(minX)} {F(minY)}))', {srid.ToString(CultureInfo.InvariantCulture)})";
                predicates.Add(FormatEnvelopePredicate(spatial.SpatialRelationship, feature, filter));
            }
            else
            {
                predicates.Add(FormatGeometryPredicate(mapping, spatial, parameters));
            }
        }

        if (predicates.Count > 0)
        {
            sql.Append(" WHERE ").Append(string.Join(" AND ", predicates));
        }
    }

    private static void AppendOrderBy(StringBuilder sql, DatabricksLayerMapping mapping, FeatureQuery query)
    {
        if (RelationalFeatureStoreHelpers.RequiresPrimaryKeyPageOrder(query))
        {
            sql.Append(" ORDER BY ").Append(Dialect.QuoteIdentifier(mapping.PrimaryKeyColumn));
            return;
        }

        if (query.OrderBy is not { Length: > 0 } orderBy)
        {
            return;
        }

        var scope = CreateFieldScope(mapping);
        var clauses = new List<string>(orderBy.Length);
        var ordersByPrimaryKey = false;
        foreach (var clause in orderBy)
        {
            DatabricksIdentifier.ValidateAttributeName(clause.Field);
            var resolved = RelationalFeatureStoreHelpers.ResolveDeclaredField(scope, clause.Field, "ORDER BY");
            ordersByPrimaryKey |= string.Equals(resolved, mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase);
            clauses.Add($"{Dialect.QuoteIdentifier(resolved)} {(clause.Ascending ? "ASC" : "DESC")}");
        }

        if (!query.Distinct
            && (query.Limit.HasValue || query.Offset is > 0 || query.AfterFeatureId.HasValue)
            && !ordersByPrimaryKey)
        {
            clauses.Add($"{Dialect.QuoteIdentifier(mapping.PrimaryKeyColumn)} ASC");
        }

        sql.Append(" ORDER BY ").Append(string.Join(", ", clauses));
    }

    private static void AppendPaging(StringBuilder sql, FeatureQuery query)
    {
        if (query.Limit is int limit)
        {
            var effectiveLimit = limit < 0 ? 0 : limit;
            sql.Append(" LIMIT ").Append(effectiveLimit.ToString(CultureInfo.InvariantCulture));
        }

        if (query.Offset is int offset && offset > 0)
        {
            sql.Append(" OFFSET ").Append(offset.ToString(CultureInfo.InvariantCulture));
        }
    }

    public static DatabricksSqlStatement BuildStatistics(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        query = PrepareSupportedQuery(mapping, query);

        if (!query.OutStatistics.HasValue || query.OutStatistics.Value.IsDefaultOrEmpty)
        {
            // No aggregates requested: return an empty result rather than a malformed SELECT.
            return DatabricksSqlStatement.WithoutParameters("SELECT 1 WHERE FALSE");
        }

        var statistics = query.OutStatistics.Value;
        var parameters = new List<DatabricksSqlParameter>();
        var sql = new StringBuilder("SELECT ");

        var resolvedGroupByColumns = ResolveGroupByColumns(mapping, query);
        var groupByColumns = resolvedGroupByColumns.Select(Dialect.QuoteIdentifier).ToList();
        if (groupByColumns.Count > 0)
        {
            sql.Append(string.Join(", ", groupByColumns)).Append(", ");
        }

        sql.Append(BuildStatisticColumns(mapping, statistics));
        sql.Append(" FROM ").Append(mapping.QualifiedTable());
        AppendWhere(sql, mapping, query, parameters);

        if (groupByColumns.Count > 0)
        {
            sql.Append(" GROUP BY ").Append(string.Join(", ", groupByColumns));
        }

        AppendStatisticsHaving(sql, mapping, query, parameters);
        RelationalFeatureStoreHelpers.AppendStatisticsOrderBy(new StatisticsOrderByRequest
        {
            Sql = sql,
            Statistics = statistics,
            ResolvedGroupByColumns = resolvedGroupByColumns,
            Query = query,
            QuoteAttribute = QuoteValidatedAttribute,
        });
        AppendPaging(sql, query);

        return new DatabricksSqlStatement(sql.ToString(), parameters);
    }

    public static DatabricksSqlStatement BuildH3Aggregation(
        DatabricksLayerMapping mapping,
        FeatureQuery query,
        H3AggregationQuery h3Query)
    {
        h3Query.RejectSummaryDefinitions();

        ArgumentNullException.ThrowIfNull(mapping);
        query = PrepareSupportedQuery(mapping, query);
        GuardUnsupportedOutputSrid(mapping, query);

        if (h3Query.Resolution is < H3AggregationQuery.MinResolution or > H3AggregationQuery.MaxResolution)
        {
            throw new ArgumentOutOfRangeException(
                nameof(h3Query),
                $"H3 resolution must be between {H3AggregationQuery.MinResolution} and {H3AggregationQuery.MaxResolution}.");
        }

        if (h3Query.KRingDistance is < 0 or > H3AggregationQuery.MaxKRingDistance)
        {
            throw new ArgumentOutOfRangeException(
                nameof(h3Query),
                $"H3 k-ring distance must be between 0 and {H3AggregationQuery.MaxKRingDistance}.");
        }

        if (mapping.Srid != 4326)
        {
            throw new NotSupportedException(
                $"Databricks H3 aggregation requires WGS 84 (EPSG:4326) geometry; layer {mapping.LayerId} uses SRID {mapping.Srid}.");
        }

        var parameters = new List<DatabricksSqlParameter>
        {
            new("h3_res", h3Query.Resolution.ToString(CultureInfo.InvariantCulture), "INT"),
        };

        var sql = new StringBuilder();
        var geom = Dialect.QuoteIdentifier(mapping.GeometryColumn);
        var cellExpr = $"h3_longlatash3string(st_x(st_centroid({geom})), st_y(st_centroid({geom})), :h3_res)";
        var polyfillCteLength = 0;

        if (h3Query.PolyfillGeometry is { Length: > 0 })
        {
            if (h3Query.PolyfillSrid is > 0 and not 4326)
            {
                throw new NotSupportedException(
                    $"Databricks H3 polyfill requires WGS 84 (EPSG:4326) geometry; received SRID {h3Query.PolyfillSrid.Value}.");
            }

            var wkb = WkbSridNormalizer.RemoveEmbeddedSrid(h3Query.PolyfillGeometry);
            parameters.Add(new DatabricksSqlParameter("h3_polyfill", Convert.ToHexString(wkb), "STRING"));
            sql.Append("WITH polyfill_cells AS (SELECT EXPLODE(h3_polyfillash3string(st_astext(st_geomfromwkb(unhex(:h3_polyfill), 4326)), :h3_res)) AS cell)");
            polyfillCteLength = sql.Length;
            sql.Append(' ');
        }

        sql.Append("SELECT _h3cell AS `cellIndex`, h3_boundaryasgeojson(_h3cell) AS `cellGeometry`");
        if (h3Query.OutStatistics is { IsDefaultOrEmpty: false } stats)
        {
            sql.Append(", ").Append(BuildStatisticColumns(mapping, stats));
        }
        else
        {
            sql.Append(", COUNT(").Append(Dialect.QuoteIdentifier(mapping.PrimaryKeyColumn)).Append(") AS `count`");
        }

        sql.Append(" FROM (SELECT *, ").Append(cellExpr).Append(" AS _h3cell FROM ").Append(mapping.QualifiedTable());
        var innerWhere = new StringBuilder();
        AppendWhere(innerWhere, mapping, query, parameters);
        if (innerWhere.Length > 0)
        {
            sql.Append(innerWhere).Append(" AND ").Append(geom).Append(" IS NOT NULL");
        }
        else
        {
            sql.Append(" WHERE ").Append(geom).Append(" IS NOT NULL");
        }

        sql.Append(") _src");

        if (polyfillCteLength > 0)
        {
            sql.Append(" WHERE _h3cell IN (SELECT cell FROM polyfill_cells)");
        }

        sql.Append(" GROUP BY _h3cell");

        if (h3Query.KRingDistance is > 0)
        {
            var innerSql = sql.ToString();
            sql.Clear();
            if (polyfillCteLength > 0)
            {
                sql.Append(innerSql[..polyfillCteLength]);
                sql.Append(", aggregated AS (");
                sql.Append(innerSql[(polyfillCteLength + 1)..]);
            }
            else
            {
                sql.Append("WITH aggregated AS (");
                sql.Append(innerSql);
            }

            parameters.Add(new DatabricksSqlParameter("h3_kring", h3Query.KRingDistance.Value.ToString(CultureInfo.InvariantCulture), "INT"));
            sql.Append(") SELECT neighbor AS `cellIndex`, h3_boundaryasgeojson(neighbor) AS `cellGeometry`");
            AppendH3KRingReaggregateColumns(sql, h3Query);
            sql.Append(" FROM aggregated a LATERAL VIEW EXPLODE(h3_kring(a.`cellIndex`, :h3_kring)) _k AS neighbor GROUP BY neighbor");
        }
        else
        {
            sql.Append(" ORDER BY COUNT(*) DESC");
        }

        if (h3Query.MaxCells is > 0)
        {
            sql.Append(" LIMIT ").Append(h3Query.MaxCells.Value.ToString(CultureInfo.InvariantCulture));
        }

        return new DatabricksSqlStatement(sql.ToString(), parameters);
    }

    private static void AppendH3KRingReaggregateColumns(StringBuilder sql, H3AggregationQuery h3Query)
    {
        if (h3Query.OutStatistics is not { IsDefaultOrEmpty: false } stats)
        {
            sql.Append(", SUM(a.`count`) AS `count`");
            return;
        }

        foreach (var stat in stats)
        {
            DatabricksIdentifier.ValidateIdentifier(stat.OutStatisticFieldName);
            var alias = Dialect.QuoteIdentifier(stat.OutStatisticFieldName);
            var agg = stat.StatisticType switch
            {
                StatisticType.Count or StatisticType.Sum => $"SUM(a.{alias})",
                StatisticType.Min => $"MIN(a.{alias})",
                StatisticType.Max => $"MAX(a.{alias})",
                StatisticType.Stddev or StatisticType.Var => throw new NotSupportedException(
                    $"Databricks H3 k-ring re-aggregation does not support '{stat.StatisticType}' statistics."),
                _ => $"AVG(a.{alias})",
            };
            sql.Append(", ").Append(agg).Append(" AS ").Append(alias);
        }
    }

    private static DeclaredFieldScope CreateFieldScope(DatabricksLayerMapping mapping) => new()
    {
        LayerId = mapping.LayerId,
        PrimaryKeyColumn = mapping.PrimaryKeyColumn,
        GeometryColumn = mapping.GeometryColumn,
        AttributeColumns = mapping.AttributeColumns,
    };

    private static List<string> ResolveGroupByColumns(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        var columns = new List<string>();
        if (query.GroupByFields is { Length: > 0 } groupBy)
        {
            var scope = CreateFieldScope(mapping);
            foreach (var field in groupBy)
            {
                DatabricksIdentifier.ValidateAttributeName(field);
                columns.Add(RelationalFeatureStoreHelpers.ResolveDeclaredField(scope, field, "GROUP BY"));
            }
        }

        return columns;
    }

    private static void AppendStatisticsHaving(
        StringBuilder sql,
        DatabricksLayerMapping mapping,
        FeatureQuery query,
        List<DatabricksSqlParameter> parameters)
        => RelationalFeatureStoreHelpers.AppendStatisticsHaving(new StatisticsHavingRequest
        {
            Sql = sql,
            FieldScope = CreateFieldScope(mapping),
            Query = query,
            QuoteAttribute = QuoteValidatedAttribute,
            AddParameter = value =>
            {
                var name = "having" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                var (rendered, type) = RenderParameter(value);
                parameters.Add(new DatabricksSqlParameter(name, rendered, type));
                return ":" + name;
            },
            FormatStatistic = FormatStatisticExpression,
        });

    private static string QuoteValidatedAttribute(string fieldName)
    {
        DatabricksIdentifier.ValidateAttributeName(fieldName);
        return Dialect.QuoteIdentifier(fieldName);
    }

    private static string BuildStatisticColumns(
        DatabricksLayerMapping mapping,
        ImmutableArray<StatisticDefinition> statistics)
    {
        var scope = CreateFieldScope(mapping);
        var columns = new List<string>(statistics.Length);
        foreach (var stat in statistics)
        {
            DatabricksIdentifier.ValidateAttributeName(stat.OnStatisticField);
            DatabricksIdentifier.ValidateIdentifier(stat.OutStatisticFieldName);
            var resolved = RelationalFeatureStoreHelpers.ResolveDeclaredField(scope, stat.OnStatisticField, "OutStatistics");
            var fieldExpr = Dialect.QuoteIdentifier(resolved);
            var alias = Dialect.QuoteIdentifier(stat.OutStatisticFieldName);
            var statExpr = FormatStatisticExpression(stat.StatisticType, fieldExpr);
            columns.Add($"{statExpr} AS {alias}");
        }

        return string.Join(", ", columns);
    }

    private static string FormatStatisticExpression(StatisticType statisticType, string fieldExpr)
        => statisticType switch
        {
            StatisticType.Count => $"COUNT({fieldExpr})",
            StatisticType.Sum => $"SUM({fieldExpr})",
            StatisticType.Min => $"MIN({fieldExpr})",
            StatisticType.Max => $"MAX({fieldExpr})",
            StatisticType.Avg => $"AVG({fieldExpr})",
            // Spark SQL exposes sample stddev/variance as STDDEV_SAMP / VAR_SAMP.
            StatisticType.Stddev => $"STDDEV_SAMP({fieldExpr})",
            StatisticType.Var => $"VAR_SAMP({fieldExpr})",
            _ => throw new NotSupportedException(
                $"Statistic type '{statisticType}' is not supported by the Databricks provider."),
        };

    private static string? TranslateWhere(
        DatabricksLayerMapping mapping,
        FeatureQuery query,
        List<DatabricksSqlParameter> parameters)
    {
        if (ResolveFilterExpression(query) is not { } expression)
        {
            return null;
        }

        var context = BuildTranslationContext(mapping);
        var translator = new DatabricksSqlFilterTranslator();
        var fragment = translator.Translate(expression, context);

        // Re-base the translated :pN markers onto the statement's running parameter sequence so
        // they never collide with object-id (:oidN) bindings emitted elsewhere in the WHERE.
        return RebindParameters(fragment, parameters);
    }

    // OGC API Features CQL2 and OData $filter reach the provider as a fragment translated for the
    // primary provider; its provider-neutral source expression is re-translated for Databricks.
    private static FilterExpression? ResolveFilterExpression(FeatureQuery query)
    {
        if (string.IsNullOrWhiteSpace(query.Where))
        {
            return query.SqlFilter?.SourceExpression;
        }

        try
        {
            return new GeoServicesSqlParser().Parse(query.Where);
        }
        catch (ArgumentException ex)
        {
            throw new NotSupportedException(
                $"Databricks provider could not translate the where clause: {ex.Message}", ex);
        }
    }

    private static string RebindParameters(SqlFragment fragment, List<DatabricksSqlParameter> parameters)
    {
        var sql = fragment.Sql;
        var first = parameters.Count;
        var count = fragment.Parameters.Count;
        if (count > 0)
        {
            // Scan outside backtick-quoted identifiers and single-quoted string literals so
            // colon-containing attribute names such as `eo:p0_band` are never rewritten.
            var sb = new StringBuilder(sql.Length + 16);
            var i = 0;
            while (i < sql.Length)
            {
                var ch = sql[i];
                if (ch is '`' or '\'')
                {
                    var quote = ch;
                    sb.Append(quote);
                    i++;
                    while (i < sql.Length)
                    {
                        var inner = sql[i++];
                        sb.Append(inner);
                        if (inner == quote)
                        {
                            if (i < sql.Length && sql[i] == quote)
                            {
                                sb.Append(sql[i++]);
                                continue;
                            }

                            break;
                        }
                    }

                    continue;
                }

                if (ch == ':' && i + 2 < sql.Length && sql[i + 1] == 'p' && char.IsAsciiDigit(sql[i + 2]))
                {
                    var startDigits = i + 2;
                    var endDigits = startDigits;
                    while (endDigits < sql.Length && char.IsAsciiDigit(sql[endDigits]))
                    {
                        endDigits++;
                    }

                    var nextIsIdent = endDigits < sql.Length && (char.IsLetterOrDigit(sql[endDigits]) || sql[endDigits] == '_');
                    if (!nextIsIdent &&
                        int.TryParse(sql.AsSpan(startDigits, endDigits - startDigits), NumberStyles.None, CultureInfo.InvariantCulture, out var paramIndex) &&
                        paramIndex >= 0 &&
                        paramIndex < count)
                    {
                        sb.Append(":f").Append((first + paramIndex).ToString(CultureInfo.InvariantCulture));
                        i = endDigits;
                        continue;
                    }
                }

                sb.Append(ch);
                i++;
            }

            sql = sb.ToString();
        }

        for (var i = 0; i < count; i++)
        {
            var (rendered, type) = RenderParameter(fragment.Parameters[i]);
            parameters.Add(new DatabricksSqlParameter($"f{first + i}", rendered, type));
        }

        return sql;
    }

    internal static (string? Value, string? Type) RenderParameter(object? value) => value switch
    {
        null => (null, null),
        bool b => (b ? "true" : "false", "BOOLEAN"),
        long l => (l.ToString(CultureInfo.InvariantCulture), "BIGINT"),
        int n => (n.ToString(CultureInfo.InvariantCulture), "INT"),
        short s => (s.ToString(CultureInfo.InvariantCulture), "SMALLINT"),
        double d => (d.ToString("R", CultureInfo.InvariantCulture), "DOUBLE"),
        float f => (f.ToString("R", CultureInfo.InvariantCulture), "DOUBLE"),
        decimal m => (m.ToString(CultureInfo.InvariantCulture), "DECIMAL(38,18)"),
        DateTimeOffset dto => (dto.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture), "TIMESTAMP"),
        DateTime dt => (dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture), "TIMESTAMP"),
        DateOnly date => (date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "DATE"),
        TimeOnly time => (time.ToString("HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture), "STRING"),
        IFormattable formattable => (formattable.ToString(null, CultureInfo.InvariantCulture), "STRING"),
        _ => (value.ToString(), "STRING"),
    };

    private static FilterTranslationContext BuildTranslationContext(DatabricksLayerMapping mapping)
    {
        var fields = new List<FilterTranslationContext.ContextField>(mapping.AttributeColumns.Count + 2)
        {
            new(mapping.PrimaryKeyColumn, MetadataV2FieldType.BigInteger, IsGeometry: false, IsPrimaryKey: true),
            new(mapping.GeometryColumn, MetadataV2FieldType.Geometry, IsGeometry: true, IsPrimaryKey: false),
        };

        foreach (var column in mapping.AttributeColumns)
        {
            fields.Add(new FilterTranslationContext.ContextField(
                column, MetadataV2FieldType.String, IsGeometry: false, IsPrimaryKey: false));
        }

        return FilterTranslationContext.FromColumns(
            fields,
            mapping.PrimaryKeyColumn,
            mapping.GeometryColumn,
            mapping.Srid,
            mapping.GeometryType,
            $"layer {mapping.LayerId}");
    }

    private static void GuardUnsupportedOutputSrid(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        if (query.OutputSrid is > 0 && mapping.Srid > 0 && query.OutputSrid.Value != mapping.Srid)
        {
            throw new NotSupportedException(
                $"Output SRID transforms are not supported by the Databricks provider " +
                $"(layer SRID is {mapping.Srid}, requested {query.OutputSrid.Value}). " +
                "Request features in the layer's storage SRID or use a PostGIS-backed layer.");
        }
    }

    private static FeatureQuery PrepareSupportedQuery(DatabricksLayerMapping mapping, FeatureQuery query)
    {
        query = NonPostgresObjectIdConstraintNormalizer.LiftSupplementalObjectIds(query, "Databricks provider", mapping.PrimaryKeyColumn);
        if (query.EnforcedSqlFilter is not null)
        {
            throw new NotSupportedException(
                "Databricks provider does not support EnforcedSqlFilter. Layers with server-enforced "
                + "definition or security filters cannot be served by this provider in this slice.");
        }

        // The shared filter pipeline emits a Postgres-flavored SqlFilter alongside the canonical
        // Where text. Re-parsing Where is valid only when SqlFilter is that translation. A
        // supplemental fragment that is not an object-id list carries predicates Where does not
        // (such as time) and must not be dropped.
        if (query.SqlFilterSupplementsWhere)
        {
            throw new NotSupportedException(
                "Databricks provider cannot execute supplemental SqlFilter predicates. "
                + "The shared translator emits Postgres-flavored SQL; a time filter or object-id "
                + "predicate that is not represented by Where would be dropped.");
        }

        if (query.SqlFilter is { SourceExpression: null } && string.IsNullOrWhiteSpace(query.Where))
        {
            throw new NotSupportedException(
                "Databricks provider cannot execute a pre-translated SqlFilter without the canonical "
                + "Where text or a provider-neutral filter expression.");
        }

        if (query.TemporalFilter is not null)
        {
            throw new NotSupportedException(
                "Databricks provider does not support TemporalFilter in this slice.");
        }

        if (query.VersionContext is { IsDefault: false } version)
        {
            var versionLabel = string.IsNullOrWhiteSpace(version.VersionName)
                ? version.VersionId?.ToString("D", CultureInfo.InvariantCulture) ?? "non-default"
                : version.VersionName;
            throw new NotSupportedException(
                $"Versioned queries (gdbVersion='{versionLabel}') are not supported by the Databricks provider in this slice. " +
                "Query the default version or use a PostGIS-backed layer.");
        }

        if (query.Distinct)
        {
            throw new NotSupportedException(
                "Distinct queries are not supported by the Databricks provider in this slice. " +
                "Apply distinct deduplication in the calling layer or use a PostGIS-backed layer.");
        }

        if (query.SpatialFilter is { } spatial)
        {
            if (spatial.Srid is > 0 && mapping.Srid > 0 && spatial.Srid.Value != mapping.Srid)
            {
                throw new NotSupportedException(
                    "Cross-SRID spatial filter is not supported by the Databricks provider: " +
                    $"filter SRID {spatial.Srid.Value.ToString(CultureInfo.InvariantCulture)} differs from layer SRID " +
                    $"{mapping.Srid.ToString(CultureInfo.InvariantCulture)}. " +
                    "Pre-project the filter geometry to SRID " +
                    $"{mapping.Srid.ToString(CultureInfo.InvariantCulture)} before submitting the request.");
            }

            var hasEnvelopeBounds = HasEnvelopeBounds(spatial);
            var supported = hasEnvelopeBounds
                ? IsSupportedEnvelopeRelationship(spatial.SpatialRelationship)
                : IsSupportedGeometryRelationship(spatial.SpatialRelationship);
            if (!supported)
            {
                throw new NotSupportedException(
                    $"Databricks provider does not support spatial relationship '{spatial.SpatialRelationship}'.");
            }

            if (!hasEnvelopeBounds && spatial.Geometry is not { Length: > 0 })
            {
                throw new ArgumentException(
                    "Spatial filter requires finite envelope bounds or a non-empty WKB geometry.");
            }
        }

        return query;
    }

    // GSR spatialRel is evaluated from the filter geometry: Within and Contains lead with the
    // filter operand. Symmetric relationships lead with the feature geometry.
    // Function names come from DatabricksSqlFilterTranslator's operator table.
    private static string FormatEnvelopePredicate(SpatialRelationship relationship, string feature, string filter)
        => relationship switch
        {
            SpatialRelationship.Intersects => SpatialCall(SpatialOperator.Intersects, feature, filter),
            SpatialRelationship.Contains => SpatialCall(SpatialOperator.Contains, filter, feature),
            SpatialRelationship.Within => SpatialCall(SpatialOperator.Within, filter, feature),
            SpatialRelationship.Crosses => SpatialCall(SpatialOperator.Crosses, feature, filter),
            SpatialRelationship.Touches => SpatialCall(SpatialOperator.Touches, feature, filter),
            SpatialRelationship.Overlaps => SpatialCall(SpatialOperator.Overlaps, feature, filter),
            SpatialRelationship.Disjoint => SpatialCall(SpatialOperator.Disjoint, feature, filter),
            SpatialRelationship.Equals => SpatialCall(SpatialOperator.Equals, feature, filter),
            _ => throw new NotSupportedException(
                $"Databricks provider does not support spatial relationship '{relationship}'."),
        };

    private static string FormatGeometryPredicate(
        DatabricksLayerMapping mapping,
        SpatialFilter spatial,
        List<DatabricksSqlParameter> parameters)
    {
        var feature = Dialect.QuoteIdentifier(mapping.GeometryColumn);
        var filter = BindFilterGeometry(spatial, mapping, parameters);
        return spatial.SpatialRelationship switch
        {
            SpatialRelationship.Intersects => SpatialCall(SpatialOperator.Intersects, feature, filter),
            SpatialRelationship.Contains => SpatialCall(SpatialOperator.Contains, filter, feature),
            SpatialRelationship.Within => SpatialCall(SpatialOperator.Within, filter, feature),
            SpatialRelationship.Disjoint => SpatialCall(SpatialOperator.Disjoint, feature, filter),
            // Envelope intersection is not a SpatialOperator. Reuse st_intersects on both envelopes.
            SpatialRelationship.EnvelopeIntersects => SpatialCall(
                SpatialOperator.Intersects, $"st_envelope({feature})", $"st_envelope({filter})"),
            _ => throw new NotSupportedException(
                $"Databricks provider does not support spatial relationship '{spatial.SpatialRelationship}'."),
        };
    }

    private static string BindFilterGeometry(
        SpatialFilter spatial,
        DatabricksLayerMapping mapping,
        List<DatabricksSqlParameter> parameters)
    {
        // st_geomfromwkb does not transform. Reject a mismatched SRID instead of comparing
        // coordinates that are not in the same CRS (no cross-SRID transform in this slice).
        var filterSrid = spatial.Srid.GetValueOrDefault();
        if (filterSrid > 0 && filterSrid != mapping.Srid)
        {
            throw new NotSupportedException(
                "Cross-SRID spatial filter is not supported by the Databricks provider: " +
                $"filter SRID {filterSrid.ToString(CultureInfo.InvariantCulture)} differs from layer SRID " +
                $"{mapping.Srid.ToString(CultureInfo.InvariantCulture)}. " +
                "Pre-project the filter geometry to SRID " +
                $"{mapping.Srid.ToString(CultureInfo.InvariantCulture)} before submitting the request.");
        }

        if (spatial.Geometry is not { Length: > 0 })
        {
            throw new ArgumentException("Spatial filter geometry WKB cannot be empty.");
        }

        var srid = filterSrid > 0 ? filterSrid : mapping.Srid;
        var name = "geom" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        // GeoServices writes EWKB (SRID flag + embedded SRID word) when the filter SRID is
        // positive. st_geomfromwkb parses ISO WKB only; st_geomfromewkb is a different
        // constructor. Strip the embedded SRID and pass it as the constructor argument.
        var wkb = WkbSridNormalizer.RemoveEmbeddedSrid(spatial.Geometry);
        parameters.Add(new DatabricksSqlParameter(name, Convert.ToHexString(wkb), "STRING"));
        return $"st_geomfromwkb(unhex(:{name}), {srid.ToString(CultureInfo.InvariantCulture)})";
    }

    private static string SpatialCall(SpatialOperator op, string left, string right)
        => DatabricksSqlFilterTranslator.FormatSpatialPredicate(op, left, right);

    private static bool HasEnvelopeBounds(SpatialFilter spatial)
        => spatial.IsSimpleEnvelope
            && spatial.EnvelopeMinX.HasValue
            && spatial.EnvelopeMinY.HasValue
            && spatial.EnvelopeMaxX.HasValue
            && spatial.EnvelopeMaxY.HasValue;

    private static bool IsSupportedEnvelopeRelationship(SpatialRelationship relationship)
        => relationship is SpatialRelationship.Intersects
            or SpatialRelationship.Contains
            or SpatialRelationship.Within
            or SpatialRelationship.Crosses
            or SpatialRelationship.Touches
            or SpatialRelationship.Overlaps
            or SpatialRelationship.Disjoint
            or SpatialRelationship.Equals;

    // Polygon/line/point geometry= filters. EnvelopeIntersects compares envelopes; the other
    // four use the shared operator table directly. Distance and KNN stay unsupported.
    private static bool IsSupportedGeometryRelationship(SpatialRelationship relationship)
        => relationship is SpatialRelationship.Intersects
            or SpatialRelationship.EnvelopeIntersects
            or SpatialRelationship.Contains
            or SpatialRelationship.Within
            or SpatialRelationship.Disjoint;

    private static string ResolveTextSearchField(DatabricksLayerMapping mapping, string field)
    {
        DatabricksIdentifier.ValidateAttributeName(field);
        var declared = mapping.AttributeColumns.FirstOrDefault(
            column => column.Equals(field, StringComparison.OrdinalIgnoreCase));
        return declared ?? throw new ArgumentException(
            $"Text search field '{field}' is not declared on layer {mapping.LayerId}.");
    }

    private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}

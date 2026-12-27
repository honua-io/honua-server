// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Redshift.Features.FeatureStore.Services;

internal static partial class RedshiftFeatureQueryBuilder
{
    private sealed class RedshiftQueryContext
    {
        public required StringBuilder Sql { get; init; }
        public required RedshiftLayerMapping Mapping { get; init; }
        public IReadOnlyList<string>? AttributeColumns { get; init; }
        public required FeatureQuery Query { get; init; }
        public required List<object> Parameters { get; init; }

        public DeclaredFieldScope CreateFieldScope()
            => RedshiftFeatureQueryBuilder.CreateFieldScope(Mapping, AttributeColumns);

        public string AddParameter(object value)
        {
            var marker = "@p" + Parameters.Count.ToString(CultureInfo.InvariantCulture);
            Parameters.Add(value);
            return marker;
        }
    }

    public static ParameterizedQuery BuildSelectQuery(RedshiftLayerMapping mapping, FeatureQuery query, IReadOnlyList<string> attributeColumns)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(attributeColumns);
        GuardUnsupportedFilters(query);
        GuardUnsupportedOutputSrid(mapping, query);

        var context = CreateQueryContext(mapping, attributeColumns, query);
        var sb = context.Sql;

        sb.Append("SELECT ").Append(mapping.QuotedPrimaryKeyColumn).Append(" AS \"__objectid\"");

        var geometryExpr = BuildGeometryWkbExpression(mapping);
        sb.Append(", ").Append(geometryExpr).Append(" AS \"__geometry\"");

        AppendAttributeColumns(sb, query, attributeColumns);

        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE 1=1");

        AppendWhereClause(context);
        AppendObjectIdsFilter(sb, mapping, query, context.Parameters);
        AppendSpatialFilter(sb, mapping, query, context.Parameters);
        AppendOrderByClause(context);
        AppendPagination(sb, query, context.Parameters);

        return new ParameterizedQuery(sb.ToString(), context.Parameters);
    }

    public static ParameterizedQuery BuildCountQuery(
        RedshiftLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        GuardUnsupportedFilters(query);

        var context = CreateQueryContext(mapping, attributeColumns, query);
        var sb = context.Sql;

        sb.Append("SELECT COUNT(*) FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE 1=1");

        AppendWhereClause(context);
        AppendObjectIdsFilter(sb, mapping, query, context.Parameters);
        AppendSpatialFilter(sb, mapping, query, context.Parameters);

        return new ParameterizedQuery(sb.ToString(), context.Parameters);
    }

    public static ParameterizedQuery BuildObjectIdsQuery(
        RedshiftLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        GuardUnsupportedFilters(query);

        var context = CreateQueryContext(mapping, attributeColumns, query);
        var sb = context.Sql;

        sb.Append("SELECT ").Append(mapping.QuotedPrimaryKeyColumn).Append(" AS \"__objectid\"");
        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE 1=1");

        AppendWhereClause(context);
        AppendObjectIdsFilter(sb, mapping, query, context.Parameters);
        AppendSpatialFilter(sb, mapping, query, context.Parameters);
        AppendOrderByClause(context);
        AppendPagination(sb, query, context.Parameters);

        return new ParameterizedQuery(sb.ToString(), context.Parameters);
    }

    public static ParameterizedQuery BuildExtentQuery(
        RedshiftLayerMapping mapping,
        FeatureQuery? query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);

        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            throw new InvalidOperationException(
                $"Layer {mapping.LayerId} has no geometry column configured; extent is not available.");
        }

        var effective = query ?? new FeatureQuery();
        GuardUnsupportedFilters(effective);
        GuardUnsupportedOutputSrid(mapping, effective);

        var context = CreateQueryContext(mapping, attributeColumns, effective);
        var sb = context.Sql;
        var geometryExpr = BuildExtentGeometryExpression(mapping);

        sb.Append("SELECT ");
        sb.Append("MIN(ST_XMin(").Append(geometryExpr).Append(")) AS \"min_x\", ");
        sb.Append("MIN(ST_YMin(").Append(geometryExpr).Append(")) AS \"min_y\", ");
        sb.Append("MAX(ST_XMax(").Append(geometryExpr).Append(")) AS \"max_x\", ");
        sb.Append("MAX(ST_YMax(").Append(geometryExpr).Append(")) AS \"max_y\"");
        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE ").Append(mapping.QuotedGeometryColumn!).Append(" IS NOT NULL");

        AppendWhereClause(context);
        AppendObjectIdsFilter(sb, mapping, effective, context.Parameters);
        AppendSpatialFilter(sb, mapping, effective, context.Parameters);

        return new ParameterizedQuery(sb.ToString(), context.Parameters);
    }

    public static ParameterizedQuery BuildStatistics(
        RedshiftLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        GuardUnsupportedFilters(query);

        if (query.OutStatistics is not { IsDefaultOrEmpty: false } statistics)
        {
            // No aggregates requested: return an empty result rather than a malformed SELECT.
            return new ParameterizedQuery("SELECT 1 WHERE FALSE", new List<object>());
        }

        var context = CreateQueryContext(mapping, attributeColumns, query);
        var sb = context.Sql;
        var resolvedGroupByColumns = ResolveGroupByColumns(mapping, attributeColumns, query);
        var groupByColumns = resolvedGroupByColumns.Select(RedshiftIdentifier.QuoteAttribute).ToList();

        RelationalFeatureStoreHelpers.AppendStatisticsBody(new()
        {
            Sql = sb,
            QuotedTableReference = mapping.QuotedTableReference,
            QuotedGroupByColumns = groupByColumns,
            StatisticColumnsSql = BuildStatisticColumns(mapping, attributeColumns, statistics),
            AppendFilters = () =>
            {
                AppendWhereClause(context);
                AppendObjectIdsFilter(sb, mapping, query, context.Parameters);
                AppendSpatialFilter(sb, mapping, query, context.Parameters);
            },
        });

        AppendStatisticsHaving(context);
        RelationalFeatureStoreHelpers.AppendStatisticsOrderBy(new() { Sql = sb, Statistics = statistics, ResolvedGroupByColumns = resolvedGroupByColumns, Query = query, QuoteAttribute = RedshiftIdentifier.QuoteAttribute });
        // Same LIMIT / OFFSET binding as SELECT. FeatureServer sends MaxRecordCount+1 so the
        // warehouse, not the server, bounds the grouped row set.
        AppendPagination(sb, query, context.Parameters);

        return new ParameterizedQuery(sb.ToString(), context.Parameters);
    }

    private static RedshiftQueryContext CreateQueryContext(
        RedshiftLayerMapping mapping,
        IReadOnlyList<string>? attributeColumns,
        FeatureQuery query)
        => new()
        {
            Sql = new StringBuilder(),
            Mapping = mapping,
            AttributeColumns = attributeColumns,
            Query = query,
            Parameters = new List<object>(),
        };

    private static DeclaredFieldScope CreateFieldScope(
        RedshiftLayerMapping mapping,
        IReadOnlyList<string>? attributeColumns)
        => new()
        {
            LayerId = mapping.LayerId,
            PrimaryKeyColumn = mapping.PrimaryKeyColumn,
            GeometryColumn = mapping.GeometryColumn,
            AttributeColumns = attributeColumns,
        };

    private static List<string> ResolveGroupByColumns(
        RedshiftLayerMapping mapping,
        IReadOnlyList<string>? attributeColumns,
        FeatureQuery query)
    {
        if (query.GroupByFields is not { IsDefaultOrEmpty: false } groupBy)
        {
            return [];
        }

        var scope = CreateFieldScope(mapping, attributeColumns);
        var columns = new List<string>(groupBy.Length);
        foreach (var field in groupBy)
        {
            _ = RedshiftIdentifier.QuoteAttribute(field);
            columns.Add(RelationalFeatureStoreHelpers.ResolveDeclaredField(scope, field, "GROUP BY"));
        }

        return columns;
    }

    private static string BuildStatisticColumns(
        RedshiftLayerMapping mapping,
        IReadOnlyList<string>? attributeColumns,
        ImmutableArray<StatisticDefinition> statistics)
    {
        var scope = CreateFieldScope(mapping, attributeColumns);
        var columns = new List<string>(statistics.Length);
        foreach (var stat in statistics)
        {
            _ = RedshiftIdentifier.QuoteAttribute(stat.OnStatisticField);
            var resolved = RelationalFeatureStoreHelpers.ResolveDeclaredField(scope, stat.OnStatisticField, "OutStatistics");
            var fieldExpr = RedshiftIdentifier.QuoteAttribute(resolved);
            var alias = RedshiftIdentifier.QuoteAttribute(stat.OutStatisticFieldName);
            columns.Add($"{StatisticExpression(stat.StatisticType, fieldExpr)} AS {alias}");
        }

        return string.Join(", ", columns);
    }

    private static void AppendStatisticsHaving(RedshiftQueryContext context)
        => RelationalFeatureStoreHelpers.AppendStatisticsHaving(new StatisticsHavingRequest
        {
            Sql = context.Sql,
            FieldScope = context.CreateFieldScope(),
            Query = context.Query,
            QuoteAttribute = RedshiftIdentifier.QuoteAttribute,
            AddParameter = context.AddParameter,
            FormatStatistic = StatisticExpression,
        });

    private static string StatisticExpression(StatisticType statisticType, string fieldExpr)
    {
        // STDDEV_SAMP / VAR_SAMP are the sample aggregates named by StatisticType.
        return statisticType switch
        {
            StatisticType.Count => $"COUNT({fieldExpr})",
            StatisticType.Sum => $"SUM({fieldExpr})",
            StatisticType.Min => $"MIN({fieldExpr})",
            StatisticType.Max => $"MAX({fieldExpr})",
            StatisticType.Avg => $"AVG(CAST({fieldExpr} AS DOUBLE PRECISION))",
            StatisticType.Stddev => $"STDDEV_SAMP({fieldExpr})",
            StatisticType.Var => $"VAR_SAMP({fieldExpr})",
            _ => throw new NotSupportedException(
                $"Statistic type '{statisticType}' is not supported by the Redshift provider."),
        };
    }

    private static string BuildGeometryWkbExpression(RedshiftLayerMapping mapping)
    {
        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            return "CAST(NULL AS VARBYTE)";
        }

        // ST_AsBinary emits OGC 2D WKB. Geography columns are cast to geometry first because
        // ST_AsBinary is defined on the geometry type in Redshift.
        return mapping.GeometryColumnType == RedshiftGeometryColumnType.Geography
            ? $"ST_AsBinary(ST_GeomFromWKB(ST_AsBinary({mapping.QuotedGeometryColumn})))"
            : $"ST_AsBinary({mapping.QuotedGeometryColumn})";
    }

    private static string BuildExtentGeometryExpression(RedshiftLayerMapping mapping)
    {
        // Redshift's bounding-box accessors (ST_XMin, …) and spatial predicates operate on
        // geometry. Geography layers are round-tripped through ST_AsBinary/ST_GeomFromWKB with
        // SRID 4326 so the resulting geometry preserves WGS 84 SRID and matches filter operands.
        if (mapping.GeometryColumnType == RedshiftGeometryColumnType.Geography)
        {
            var srid = mapping.Srid is > 0 ? mapping.Srid.Value : SpatialConstants.DefaultSrid;
            return $"ST_GeomFromWKB(ST_AsBinary({mapping.QuotedGeometryColumn!}), {srid.ToString(CultureInfo.InvariantCulture)})";
        }

        return mapping.QuotedGeometryColumn!;
    }

    private static void AppendAttributeColumns(StringBuilder sb, FeatureQuery query, IReadOnlyList<string> attributeColumns)
    {
        if (query.ExcludeAttributes || attributeColumns.Count == 0)
        {
            return;
        }

        // Null/default OutFields projects every column. An explicit empty array projects
        // none. IsEmpty throws on a default ImmutableArray, so test IsDefault first.
        IEnumerable<string> columns = attributeColumns;
        if (query.OutFields.HasValue && !query.OutFields.Value.IsDefault)
        {
            var requestedOutFields = query.OutFields.Value;
            if (requestedOutFields.IsEmpty)
            {
                return;
            }

            var requested = new HashSet<string>(requestedOutFields, StringComparer.OrdinalIgnoreCase);
            columns = attributeColumns.Where(c => requested.Contains(c));
        }

        foreach (var column in columns)
        {
            sb.Append(", ").Append(RedshiftIdentifier.QuoteAttribute(column));
        }
    }

    private static void AppendWhereClause(RedshiftQueryContext context)
    {
        if (context.Query.EnforcedSqlFilter is not null)
        {
            throw new NotSupportedException(
                "Redshift provider does not support EnforcedSqlFilter. Layers with server-enforced " +
                "definition or security filters cannot be served by this provider in this slice.");
        }

        if (context.Query.TextSearch is { } search)
        {
            AppendTextSearchPredicate(context, search);
        }

        AppendWhereOrRejectSqlFilter(context);
    }

    private static void AppendTextSearchPredicate(RedshiftQueryContext context, FeatureTextSearch search)
    {
        var scope = context.CreateFieldScope();
        var predicate = FeatureTextSearchSql.Build(
            search,
            field =>
            {
                _ = RedshiftIdentifier.QuoteAttribute(field);
                var resolved = RelationalFeatureStoreHelpers.ResolveDeclaredField(scope, field, "TextSearch");
                return RedshiftIdentifier.QuoteAttribute(resolved);
            },
            context.AddParameter,
            (column, value) => $"STRPOS({column}, {value})");
        context.Sql.Append(" AND ").Append(predicate);
    }

    private static void AppendWhereOrRejectSqlFilter(RedshiftQueryContext context)
    {
        // Prefer the canonical Where text. SqlFilter on FeatureQuery is produced by the shared
        // PostGIS translator, which emits fragments Redshift's spatial layer does not implement.
        var query = NonPostgresObjectIdConstraintNormalizer.LiftSupplementalObjectIds(
            context.Query, "Redshift provider", context.Mapping.PrimaryKeyColumn);
        var objectIdsWereLifted = context.Query.SqlFilterSupplementsWhere && !query.SqlFilterSupplementsWhere;

        if (query.SqlFilterSupplementsWhere)
        {
            throw new NotSupportedException(
                "Translated FeatureQuery.SqlFilter fragments are not executable against the Redshift provider. " +
                "SqlFilter supplements Where, and the shared ISqlFilterTranslator pipeline emits PostGIS-flavored " +
                "SQL which Redshift's spatial layer does not implement. The supplemental predicates would be " +
                "dropped if Where were re-parsed alone.");
        }

        if (objectIdsWereLifted)
        {
            AppendWhereText(context, query.Where);
            AppendObjectIdsFilter(context.Sql, context.Mapping, query, context.Parameters);
            return;
        }

        if (AppendWhereText(context, query.Where))
        {
            return;
        }

        if (query.SqlFilter is not null)
        {
            throw new NotSupportedException(
                "Translated FeatureQuery.SqlFilter fragments are not executable against the Redshift provider. " +
                "The shared ISqlFilterTranslator pipeline emits PostGIS-flavored SQL which Redshift's spatial " +
                "layer does not implement. Route the request through a protocol path that populates the canonical " +
                "Where text (FeatureServer 'where'), or restrict CQL2/FES/OData $filter usage to providers that " +
                "register their own ISqlFilterTranslator.");
        }
    }

    private static bool AppendWhereText(RedshiftQueryContext context, string? where)
    {
        if (string.IsNullOrWhiteSpace(where))
        {
            return false;
        }

        var parameterized = ParseAndParameterizeWhereClause(where.Trim(), context);
        context.Sql.Append(" AND (").Append(parameterized).Append(')');
        return true;
    }

    private static void AppendObjectIdsFilter(StringBuilder sb, RedshiftLayerMapping mapping, FeatureQuery query, List<object> parameters)
    {
        if (query.AfterFeatureId is { } afterFeatureId)
        {
            sb.Append(" AND ").Append(mapping.QuotedPrimaryKeyColumn).Append(" > ").Append("@p" + parameters.Count.ToString(CultureInfo.InvariantCulture));
            parameters.Add(afterFeatureId);
        }

        if (!query.ObjectIds.HasValue || query.ObjectIds.Value.IsDefaultOrEmpty)
        {
            return;
        }

        var ids = query.ObjectIds.Value;
        const int maxParameters = 30_000;
        if (parameters.Count + ids.Length > maxParameters)
        {
            throw new NotSupportedException(
                $"The total parameter count ({(parameters.Count + ids.Length).ToString(CultureInfo.InvariantCulture)}) exceeds this provider's parameter limit of {maxParameters.ToString(CultureInfo.InvariantCulture)}.");
        }

        var placeholders = new string[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            placeholders[i] = "@p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
            parameters.Add(ids[i]);
        }

        sb.Append(" AND ").Append(mapping.QuotedPrimaryKeyColumn).Append(" IN (").Append(string.Join(", ", placeholders)).Append(')');
    }

    private static void AppendSpatialFilter(StringBuilder sb, RedshiftLayerMapping mapping, FeatureQuery query, List<object> parameters)
    {
        if (!query.SpatialFilter.HasValue)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            throw new InvalidOperationException(
                $"Layer {mapping.LayerId} has no geometry column configured; spatial filters are not supported.");
        }

        var filter = query.SpatialFilter.Value;

        if (filter.SpatialRelationship is SpatialRelationship.NearestNeighbor
            or SpatialRelationship.WithinDistance
            or SpatialRelationship.BeyondDistance)
        {
            throw new NotSupportedException(
                $"Spatial relationship '{filter.SpatialRelationship}' (distance/nearest-neighbor) is not supported by the Redshift provider in this slice.");
        }

        var geomCol = BuildExtentGeometryExpression(mapping);
        var filterExpr = BuildFilterGeometryExpression(filter, mapping, parameters);

        var clause = filter.SpatialRelationship switch
        {
            SpatialRelationship.Intersects =>
                $"ST_Intersects({geomCol}, {filterExpr})",
            SpatialRelationship.EnvelopeIntersects =>
                $"ST_Intersects(ST_Envelope({geomCol}), ST_Envelope({filterExpr}))",
            // GSR semantics: esriSpatialRelWithin = filter geometry is within feature geometry;
            // esriSpatialRelContains = filter geometry contains feature geometry. Lead with the
            // filter geometry to match the canonical PostGIS reference. Reversing the
            // operands inverts the relationship (ST_Within(A,B) == ST_Contains(B,A)) and returns
            // the wrong (typically empty) result set.
            SpatialRelationship.Within =>
                $"ST_Within({filterExpr}, {geomCol})",
            SpatialRelationship.Contains =>
                $"ST_Contains({filterExpr}, {geomCol})",
            SpatialRelationship.Disjoint =>
                $"ST_Disjoint({geomCol}, {filterExpr})",
            _ => throw new NotSupportedException(
                $"Spatial relationship '{filter.SpatialRelationship}' is not supported by the Redshift provider in this slice.")
        };

        sb.Append(" AND ").Append(clause);
    }

    private static string BuildFilterGeometryExpression(SpatialFilter filter, RedshiftLayerMapping mapping, List<object> parameters)
    {
        // Redshift spatial predicates require both operands share the same SRID; otherwise the
        // function raises an error. Mirror the SQL Server / MySQL providers and reject cross-SRID
        // filters up front with a clear, actionable error instead of a runtime failure.
        if (filter.Srid is > 0)
        {
            if (mapping.Srid is not > 0)
            {
                throw new NotSupportedException(
                    $"Cross-SRID spatial filter is not supported by the Redshift provider: " +
                    $"filter SRID {filter.Srid.Value} cannot be verified because layer {mapping.LayerId} has no configured storage SRID.");
            }

            if (filter.Srid.Value != mapping.Srid.Value)
            {
                throw new NotSupportedException(
                    $"Cross-SRID spatial filter is not supported by the Redshift provider: " +
                    $"filter SRID {filter.Srid.Value} differs from layer SRID {mapping.Srid.Value}. " +
                    $"Pre-project the filter geometry to SRID {mapping.Srid.Value} before submitting the request.");
            }
        }

        var wkbParam = "@p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        parameters.Add(WkbSridNormalizer.RemoveEmbeddedSrid(filter.Geometry));

        var srid = filter.Srid is > 0 ? filter.Srid.Value : mapping.Srid ?? 0;
        var sridLiteral = srid.ToString(CultureInfo.InvariantCulture);

        // ST_GeomFromWKB(wkb, srid) parses OGC WKB and tags the requested SRID. For geography
        // layers the parsed geometry is compared against the column after the column is converted
        // to geometry in AppendSpatialFilter.
        return $"ST_GeomFromWKB({wkbParam}, {sridLiteral})";
    }

    private static void AppendOrderByClause(RedshiftQueryContext context)
    {
        if (RelationalFeatureStoreHelpers.RequiresPrimaryKeyPageOrder(context.Query))
        {
            context.Sql.Append(" ORDER BY ").Append(context.Mapping.QuotedPrimaryKeyColumn);
            return;
        }

        RelationalFeatureStoreHelpers.AppendDeclaredOrderBy(new DeclaredOrderByRequest
        {
            Sql = context.Sql,
            FieldScope = context.CreateFieldScope(),
            Query = context.Query,
            QuoteAttribute = RedshiftIdentifier.QuoteAttribute,
        });
    }

    private static void AppendPagination(StringBuilder sb, FeatureQuery query, List<object> parameters)
    {
        if (!query.Limit.HasValue && (!query.Offset.HasValue || query.Offset.Value <= 0))
        {
            return;
        }

        if (query.Limit.HasValue)
        {
            sb.Append(" LIMIT @p").Append(parameters.Count.ToString(CultureInfo.InvariantCulture));
            parameters.Add(Math.Max(0, query.Limit.Value));
        }

        var offset = query.Offset.GetValueOrDefault(0);
        if (offset > 0)
        {
            sb.Append(" OFFSET @p").Append(parameters.Count.ToString(CultureInfo.InvariantCulture));
            parameters.Add(offset);
        }
    }

    private static void GuardUnsupportedFilters(FeatureQuery query)
    {
        if (query.EnforcedMaskedFields is { IsDefaultOrEmpty: false })
        {
            throw new NotSupportedException(
                "Field masks (EnforcedMaskedFields) are not supported by the Redshift provider. " +
                "Configure field-mask policies only on Postgres layers, or remove the field masks targeting this layer.");
        }

        if (query.TemporalFilter.HasValue)
        {
            throw new NotSupportedException(
                "Temporal filters are not supported by the Redshift provider in this slice.");
        }

        if (query.VersionContext is { IsDefault: false } version)
        {
            var versionLabel = string.IsNullOrWhiteSpace(version.VersionName)
                ? version.VersionId?.ToString("D", CultureInfo.InvariantCulture) ?? "non-default"
                : version.VersionName;
            throw new NotSupportedException(
                $"Versioned queries (gdbVersion='{versionLabel}') are not supported by the Redshift provider in this slice. " +
                "Query the default version or use a PostGIS-backed layer.");
        }

        if (query.Distinct)
        {
            throw new NotSupportedException(
                "Distinct queries are not supported by the Redshift provider in this slice. " +
                "Apply distinct deduplication in the calling layer or use a PostGIS-backed layer.");
        }
    }

    private static void GuardUnsupportedOutputSrid(RedshiftLayerMapping mapping, FeatureQuery query)
    {
        if (query.OutputSrid is not > 0 || string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            return;
        }

        if (mapping.Srid is not > 0)
        {
            throw new NotSupportedException(
                $"Output SRID transforms are not supported by the Redshift provider " +
                $"(layer {mapping.LayerId} has no configured storage SRID, requested {query.OutputSrid.Value}). " +
                "Configure the layer's storage SRID or use a PostGIS-backed layer.");
        }

        if (query.OutputSrid.Value != mapping.Srid.Value)
        {
            throw new NotSupportedException(
                $"Output SRID transforms are not supported by the Redshift provider " +
                $"(layer SRID is {mapping.Srid.Value}, requested {query.OutputSrid.Value}). " +
                "Request features in the layer's storage SRID or use a PostGIS-backed layer.");
        }
    }

    private static string ParseAndParameterizeWhereClause(string whereClause, RedshiftQueryContext context)
        => RelationalFeatureStoreHelpers.RenderWarehouseWhereClause(
            whereClause,
            new WarehouseWhereClauseRequest
            {
                FieldScope = context.CreateFieldScope(),
                QuoteAttribute = RedshiftIdentifier.QuoteAttribute,
                AddParameter = context.AddParameter,
            });
}

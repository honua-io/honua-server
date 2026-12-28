// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Queries.Filters;
using Honua.Core.Features.FeatureStore.Services;

namespace Honua.Db.SqlServer.Features.FeatureStore.Services;

internal static partial class SqlServerFeatureQueryBuilder
{
    internal const string ProviderLabel = "SQL Server";

    public static ParameterizedQuery BuildSelectQuery(SqlServerLayerMapping mapping, FeatureQuery query, IReadOnlyList<string> attributeColumns)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(attributeColumns);
        query = NormalizeConstraints(query, translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(query);
        GuardUnsupportedOutputSrid(mapping, query);

        var sb = new StringBuilder();
        var parameters = new List<object>();

        var projectedAttributes = ResolveProjectedAttributeColumns(query, attributeColumns);
        if (query.Distinct)
        {
            // Distinct values are attribute tuples. A real primary key or geometry would
            // make every row unique, so the reader still sees a non-null id (literal 0)
            // and a null geometry while DISTINCT applies only to the projected attributes.
            sb.Append("SELECT DISTINCT 0 AS [__objectid], CAST(NULL AS varbinary(max)) AS [__geometry]");
            AppendQuotedAttributeColumns(sb, projectedAttributes);
        }
        else
        {
            sb.Append("SELECT ").Append(mapping.QuotedPrimaryKeyColumn).Append(" AS [__objectid]");

            var geometryExpr = BuildGeometryWkbExpression(mapping);
            sb.Append(", ").Append(geometryExpr).Append(" AS [__geometry]");
            AppendQuotedAttributeColumns(sb, projectedAttributes);
        }

        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(query.Limit is <= 0 ? " WHERE 1=0" : " WHERE 1=1");

        AppendWhereClause(new() { Sql = sb, Mapping = mapping, AttributeColumns = attributeColumns, Query = query, Parameters = parameters });
        AppendObjectIdsFilter(sb, mapping, query, parameters);
        AppendSpatialFilter(sb, mapping, query, parameters);
        if (query.Distinct)
        {
            if (IsPaging(query) || query.OrderBy is { IsDefaultOrEmpty: false })
            {
                AppendDistinctOrderBy(sb, query, projectedAttributes);
            }
        }
        else
        {
            AppendOrderByClause(sb, mapping, attributeColumns, query);
        }

        AppendPagination(sb, mapping, query, parameters, suppressPrimaryKeyTiebreaker: query.Distinct);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public static ParameterizedQuery BuildCountQuery(SqlServerLayerMapping mapping, FeatureQuery query)
        => BuildCountQuery(mapping, query, attributeColumns: null);

    public static ParameterizedQuery BuildCountQuery(
        SqlServerLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string>? attributeColumns)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        query = NormalizeConstraints(query, translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(query);

        var sb = new StringBuilder();
        var parameters = new List<object>();
        var declaredAttributes = attributeColumns ?? [];

        if (!query.Distinct)
        {
            sb.Append("SELECT COUNT_BIG(*) FROM ").Append(mapping.QuotedTableReference);
            sb.Append(" WHERE 1=1");

            AppendWhereClause(new() { Sql = sb, Mapping = mapping, AttributeColumns = declaredAttributes, Query = query, Parameters = parameters });
            AppendObjectIdsFilter(sb, mapping, query, parameters);
            AppendSpatialFilter(sb, mapping, query, parameters);

            return new ParameterizedQuery(sb.ToString(), parameters);
        }

        var projectedAttributes = attributeColumns is null
            ? []
            : ResolveProjectedAttributeColumns(query, attributeColumns);
        sb.Append("SELECT COUNT_BIG(*) FROM (SELECT DISTINCT ");
        if (projectedAttributes.Count == 0)
        {
            sb.Append('1');
        }
        else
        {
            sb.Append(string.Join(", ", projectedAttributes.Select(SqlServerIdentifier.QuoteAttribute)));
        }

        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE 1=1");

        AppendWhereClause(new() { Sql = sb, Mapping = mapping, AttributeColumns = declaredAttributes, Query = query, Parameters = parameters });
        AppendObjectIdsFilter(sb, mapping, query, parameters);
        AppendSpatialFilter(sb, mapping, query, parameters);
        sb.Append(") AS distinct_values");

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public static ParameterizedQuery BuildObjectIdsQuery(
        SqlServerLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        var declaredAttributes = attributeColumns ?? [];
        query = NormalizeConstraints(query, translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(query);

        var sb = new StringBuilder();
        var parameters = new List<object>();

        sb.Append("SELECT ").Append(mapping.QuotedPrimaryKeyColumn).Append(" AS [__objectid]");
        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(query.Limit is <= 0 ? " WHERE 1=0" : " WHERE 1=1");

        AppendWhereClause(new() { Sql = sb, Mapping = mapping, AttributeColumns = declaredAttributes, Query = query, Parameters = parameters });
        AppendObjectIdsFilter(sb, mapping, query, parameters);
        AppendSpatialFilter(sb, mapping, query, parameters);
        AppendOrderByClause(sb, mapping, declaredAttributes, query);
        AppendPagination(sb, mapping, query, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public static ParameterizedQuery BuildExtentQuery(
        SqlServerLayerMapping mapping,
        FeatureQuery? query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);

        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            throw new InvalidOperationException(
                $"Layer {mapping.LayerId} has no geometry column configured; extent is not available.");
        }

        var sb = new StringBuilder();
        var parameters = new List<object>();
        var geometryColumn = mapping.QuotedGeometryColumn!;
        var isGeography = mapping.GeometryColumnType == SqlServerGeometryColumnType.Geography;
        var sridLiteral = (mapping.Srid is > 0 ? mapping.Srid.Value : 4326).ToString(CultureInfo.InvariantCulture);
        var extentGeometryExpr = isGeography
            ? $"geometry::STGeomFromWKB({geometryColumn}.STAsBinary(), {sridLiteral})"
            : geometryColumn;

        sb.Append("SELECT ");
        AppendEnvelopeAggregateBounds(sb);
        sb.Append("FROM (SELECT geometry::EnvelopeAggregate(").Append(extentGeometryExpr).Append(") AS envelope FROM ");
        sb.Append(mapping.QuotedTableReference);
        sb.Append(" WHERE ").Append(geometryColumn).Append(" IS NOT NULL");

        var effective = NormalizeConstraints(query ?? new FeatureQuery(), translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(effective);
        GuardUnsupportedOutputSrid(mapping, effective);
        AppendWhereClause(new() { Sql = sb, Mapping = mapping, AttributeColumns = attributeColumns ?? [], Query = effective, Parameters = parameters });
        AppendObjectIdsFilter(sb, mapping, effective, parameters);
        AppendSpatialFilter(sb, mapping, effective, parameters);

        sb.Append(") AS aggregated");

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    private static void AppendEnvelopeAggregateBounds(StringBuilder sb)
    {
        // EnvelopeAggregate collapses a single point to a 1-point POINT and a collinear
        // horizontal/vertical extent to a 2-point LINESTRING, where STPointN(3) returns NULL.
        sb.Append("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STX WHEN 2 THEN IIF(envelope.STPointN(1).STX <= envelope.STPointN(2).STX, envelope.STPointN(1).STX, envelope.STPointN(2).STX) ELSE envelope.STPointN(1).STX END AS [min_x], ");
        sb.Append("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STY WHEN 2 THEN IIF(envelope.STPointN(1).STY <= envelope.STPointN(2).STY, envelope.STPointN(1).STY, envelope.STPointN(2).STY) ELSE envelope.STPointN(1).STY END AS [min_y], ");
        sb.Append("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STX WHEN 2 THEN IIF(envelope.STPointN(1).STX >= envelope.STPointN(2).STX, envelope.STPointN(1).STX, envelope.STPointN(2).STX) ELSE envelope.STPointN(3).STX END AS [max_x], ");
        sb.Append("CASE envelope.STNumPoints() WHEN 1 THEN envelope.STPointN(1).STY WHEN 2 THEN IIF(envelope.STPointN(1).STY >= envelope.STPointN(2).STY, envelope.STPointN(1).STY, envelope.STPointN(2).STY) ELSE envelope.STPointN(3).STY END AS [max_y] ");
    }

    private static void GuardUnsupportedQueryFeatures(FeatureQuery query)
    {
        if (query.EnforcedMaskedFields is { IsDefaultOrEmpty: false })
        {
            throw new NotSupportedException(
                "Field masks (EnforcedMaskedFields) are not supported by the SQL Server provider. " +
                "Configure field-mask policies only on Postgres layers, or remove the field masks targeting this layer.");
        }

        if (query.TemporalFilter.HasValue)
        {
            throw new NotSupportedException(
                "Temporal filters are not supported by the SQL Server provider in this slice. " +
                "Apply temporal filtering in the calling layer or use a PostGIS-backed layer.");
        }

        if (query.VersionContext is { IsDefault: false } version)
        {
            var versionLabel = string.IsNullOrWhiteSpace(version.VersionName)
                ? version.VersionId?.ToString("D", CultureInfo.InvariantCulture) ?? "non-default"
                : version.VersionName;
            throw new NotSupportedException(
                $"Versioned queries (gdbVersion='{versionLabel}') are not supported by the SQL Server provider in this slice. " +
                "Query the default version or use a PostGIS-backed layer.");
        }
    }

    private static void GuardUnsupportedOutputSrid(SqlServerLayerMapping mapping, FeatureQuery query)
    {
        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            return;
        }

        var requested = query.OutputSrid is > 0
            ? query.OutputSrid
            : mapping.AdvertisedSrid ?? query.SpatialReferenceSrid;
        if (requested is not > 0)
        {
            return;
        }

        if (mapping.Srid is not > 0)
        {
            throw new NotSupportedException(
                $"Output SRID transforms are not supported by the SQL Server provider " +
                $"(layer {mapping.LayerId} has no configured storage SRID, requested {requested.Value}). " +
                "Configure the layer's storage SRID or use a PostGIS-backed layer.");
        }

        if (!mapping.MatchesStorageSrid(requested.Value))
        {
            throw new NotSupportedException(
                $"Output SRID transforms are not supported by the SQL Server provider " +
                $"(layer SRID is {mapping.Srid.Value}, requested {requested.Value}). " +
                "Request features in the layer's storage SRID or use a PostGIS-backed layer.");
        }
    }

    internal static FeatureQuery NormalizeConstraints(
        FeatureQuery query,
        SqlFragment? translationOfWhere,
        bool translationProved,
        string? primaryKeyColumn = null)
        => NonPostgresObjectIdConstraintNormalizer.Normalize(
            query,
            translationOfWhere,
            translationProved,
            ProviderLabel,
            primaryKeyColumn);

    private static string BuildGeometryWkbExpression(SqlServerLayerMapping mapping)
    {
        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            return "CAST(NULL AS varbinary(max))";
        }

        // STAsBinary() emits OGC 2D WKB; any Z/M ordinates on the source geometry are dropped
        // (documented limitation matching other providers — see OracleFeatureQueryBuilder.cs).
        // Use AsBinaryZM() instead if 3D/measured geometry support is required in a future slice.
        return $"{mapping.QuotedGeometryColumn}.STAsBinary()";
    }

    private static List<string> ResolveProjectedAttributeColumns(FeatureQuery query, IReadOnlyList<string> attributeColumns)
    {
        if (query.ExcludeAttributes || attributeColumns.Count == 0)
        {
            return [];
        }

        // Null/default OutFields projects every column. An explicit empty array projects
        // none. IsEmpty throws on a default ImmutableArray, so test IsDefault first.
        IEnumerable<string> columns = attributeColumns;
        if (query.OutFields.HasValue && !query.OutFields.Value.IsDefault)
        {
            var requestedOutFields = query.OutFields.Value;
            if (requestedOutFields.IsEmpty)
            {
                return [];
            }

            var requested = new HashSet<string>(requestedOutFields, StringComparer.OrdinalIgnoreCase);
            columns = attributeColumns.Where(c => requested.Contains(c));
        }

        return columns.ToList();
    }

    private static void AppendQuotedAttributeColumns(StringBuilder sb, IReadOnlyList<string> projectedAttributes)
    {
        foreach (var column in projectedAttributes)
        {
            sb.Append(", ").Append(SqlServerIdentifier.QuoteAttribute(column));
        }
    }

    private sealed class SqlServerWhereContext
    {
        public required StringBuilder Sql { get; init; }
        public required SqlServerLayerMapping Mapping { get; init; }
        public required IReadOnlyList<string> AttributeColumns { get; init; }
        public required FeatureQuery Query { get; init; }
        public required List<object> Parameters { get; init; }
    }

    private static void AppendWhereClause(SqlServerWhereContext context)
    {
        if (context.Query.EnforcedSqlFilter is { } filter)
        {
            if (filter.Dialect != "sqlserver" || filter.SourceExpression is null)
            {
                throw new NotSupportedException("SQL Server requires a translated T-SQL expression for EnforcedSqlFilter.");
            }
            context.Sql.Append(" AND (").Append(SqlFragmentHelpers.RenumberSqlFragmentParameters(filter.Sql, context.Parameters.Count)).Append(')');
            context.Parameters.AddRange(filter.Parameters.Select(value => value ?? DBNull.Value));
        }

        if (context.Query.TextSearch is { } search)
        {
            AppendTextSearchPredicate(context, search);
        }

        AppendWhereOrRejectSqlFilter(context);
    }

    private static void AppendTextSearchPredicate(SqlServerWhereContext context, FeatureTextSearch search)
    {
        var predicate = FeatureTextSearchSql.Build(
            search,
            field => SqlServerIdentifier.QuoteAttribute(
                ResolveTextSearchField(context.Mapping, context.AttributeColumns, field)),
            text =>
            {
                var marker = "@p" + context.Parameters.Count.ToString(CultureInfo.InvariantCulture);
                context.Parameters.Add(text);
                return marker;
            },
            (column, value) => $"CHARINDEX({value}, {column})");
        context.Sql.Append(" AND ").Append(predicate);
    }

    private static void AppendWhereOrRejectSqlFilter(SqlServerWhereContext context)
    {
        // Prefer the canonical Where text. SqlFilter on FeatureQuery is produced by the shared
        // ISqlFilterTranslator pipeline, which emits Postgres-flavored SQL that is not valid T-SQL.
        if (!string.IsNullOrWhiteSpace(context.Query.Where))
        {
            if (context.Query.SqlFilter is not null)
            {
                throw new NotSupportedException(
                    "SQL Server cannot safely combine canonical Where text with a translated SqlFilter. " +
                    "Submit the additional constraints through provider-neutral FeatureQuery properties.");
            }

            var parameterized = ParseAndParameterizeWhereClause(
                context.Query.Where!.Trim(),
                context.Mapping,
                context.AttributeColumns,
                context.Parameters);
            context.Sql.Append(" AND (").Append(parameterized).Append(')');
            return;
        }

        if (context.Query.SqlFilter is not null)
        {
            throw new NotSupportedException(
                "Translated FeatureQuery.SqlFilter fragments are not executable against the SQL Server provider. " +
                "The shared ISqlFilterTranslator pipeline emits Postgres-flavored SQL which is not valid T-SQL. " +
                "Route the request through a protocol path that populates the canonical Where text (FeatureServer 'where'), " +
                "or restrict CQL2/FES/OData $filter usage to providers that register their own ISqlFilterTranslator.");
        }
    }

    private static void AppendObjectIdsFilter(StringBuilder sb, SqlServerLayerMapping mapping, FeatureQuery query, List<object> parameters)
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
        // SQL Server rejects statements with more than 2100 parameters. Keep a short IN list
        // and bind a longer id set as one JSON array.
        if (ids.Length > 2000 || parameters.Count + ids.Length > 2000)
        {
            var placeholder = "@p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
            parameters.Add(FormatObjectIdJsonArray(ids));
            sb.Append(" AND ").Append(mapping.QuotedPrimaryKeyColumn)
                .Append(" IN (SELECT CAST([value] AS bigint) FROM OPENJSON(")
                .Append(placeholder)
                .Append("))");
            return;
        }

        var placeholders = new string[ids.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            placeholders[i] = "@p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
            parameters.Add(ids[i]);
        }

        sb.Append(" AND ").Append(mapping.QuotedPrimaryKeyColumn).Append(" IN (").Append(string.Join(", ", placeholders)).Append(')');
    }

    private static string FormatObjectIdJsonArray(ImmutableArray<long> ids)
    {
        var json = new StringBuilder(ids.Length * 4);
        json.Append('[');
        for (var i = 0; i < ids.Length; i++)
        {
            if (i > 0)
            {
                json.Append(',');
            }

            json.Append(ids[i].ToString(CultureInfo.InvariantCulture));
        }

        json.Append(']');
        return json.ToString();
    }

    private static void AppendSpatialFilter(StringBuilder sb, SqlServerLayerMapping mapping, FeatureQuery query, List<object> parameters)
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
        var geomCol = mapping.QuotedGeometryColumn!;
        var isGeography = mapping.GeometryColumnType == SqlServerGeometryColumnType.Geography;

        // STEnvelope is a geometry-only API; geography has no analogous bounding-box accessor.
        // Reject EnvelopeIntersects on geography rather than emit SQL that fails at execution.
        if (isGeography && filter.SpatialRelationship == SpatialRelationship.EnvelopeIntersects)
        {
            throw new NotSupportedException(
                "EnvelopeIntersects is not supported on SQL Server geography columns; STEnvelope is geometry-only. Use Intersects instead.");
        }

        var filterExpr = BuildFilterGeometryExpression(filter, mapping, parameters);

        var clause = filter.SpatialRelationship switch
        {
            SpatialRelationship.Intersects =>
                $"{geomCol}.STIntersects({filterExpr}) = 1",
            // A single envelope around both halves would also cover the gap across Greenwich.
            SpatialRelationship.EnvelopeIntersects when filter.AntimeridianSplit =>
                $"({geomCol}.STEnvelope().STIntersects({filterExpr}.STGeometryN(1).STEnvelope()) = 1 OR " +
                $"{geomCol}.STEnvelope().STIntersects({filterExpr}.STGeometryN(2).STEnvelope()) = 1)",
            SpatialRelationship.EnvelopeIntersects =>
                $"{geomCol}.STEnvelope().STIntersects({filterExpr}.STEnvelope()) = 1",
            // Keep the indexed table column as the method receiver so SQL Server utilizes its
            // spatial index. In GeoServices/Honua semantics, SpatialRelationship.Within means
            // the query filter geometry is within the feature (feature contains filter), and
            // Contains means the query filter geometry contains the feature (feature within filter).
            SpatialRelationship.Within =>
                $"{geomCol}.STContains({filterExpr}) = 1",
            SpatialRelationship.Contains =>
                $"{geomCol}.STWithin({filterExpr}) = 1",
            SpatialRelationship.Disjoint =>
                $"{geomCol}.STDisjoint({filterExpr}) = 1",
            _ => throw new NotSupportedException(
                $"Spatial relationship '{filter.SpatialRelationship}' is not supported by the SQL Server provider in this slice.")
        };

        sb.Append(" AND ").Append(clause);
    }

    private static string BuildFilterGeometryExpression(SpatialFilter filter, SqlServerLayerMapping mapping, List<object> parameters)
    {
        // SQL Server spatial methods (STIntersects, STWithin, …) return NULL when the two
        // operands have different SRIDs, causing the predicate to evaluate as NOT 1=1 and the
        // query to silently return zero rows. The MySQL provider throws NotSupportedException for
        // cross-SRID filters. Mirror that contract here so callers receive a clear error instead
        // of an empty result set.
        if (filter.Srid is > 0 && !mapping.MatchesStorageSrid(filter.Srid.Value))
        {
            var layerSridDescription = mapping.Srid.HasValue
                ? mapping.Srid.Value.ToString(CultureInfo.InvariantCulture)
                : "unset (null)";
            throw new NotSupportedException(
                $"Cross-SRID spatial filter is not supported by the SQL Server provider: " +
                $"filter SRID {filter.Srid.Value} differs from layer SRID {layerSridDescription}. " +
                $"Pre-project the filter geometry to the layer's SRID before submitting the request.");
        }

        // SQL Server's geometry/geography static parsers require an explicit SRID. Use the
        // filter's SRID when supplied; otherwise inherit the layer SRID for safe comparison.
        // If neither is available the expression resolves to SRID 0, which causes SQL Server
        // spatial predicates to return NULL (not false) for all rows -> silent zero-row result.
        // Throw rather than silently returning nothing, mirroring the MySQL/cross-SRID contract.
        if (filter.Srid is not > 0 && !mapping.Srid.HasValue)
        {
            throw new NotSupportedException(
                "Spatial filter cannot be built: the filter geometry does not carry an SRID and the " +
                "layer mapping does not specify a storage SRID. SQL Server spatial predicates return " +
                "NULL (not false) when the geometry SRID is 0, silently producing zero rows. " +
                "Set the layer SRID in the mapping or provide an explicit SRID on the spatial filter.");
        }

        var isGeography = mapping.GeometryColumnType == SqlServerGeometryColumnType.Geography;

        // SQL Server's geography type uses the left-hand rule: a polygon's interior lies to the
        // left of each ring's traversal direction, i.e. exterior rings must be counter-clockwise
        // (and holes clockwise). GSR clients commonly emit clockwise-exterior polygons, which the
        // geography parser interprets as the polygon's complement (the "everything but this" ring)
        // and rejects with error 24205 when that complement spans more than a hemisphere. Normalize
        // polygon/multipolygon winding to CCW-exterior before serialization so every geography
        // predicate sees the intended region. The geometry (planar) type is orientation-insensitive,
        // so it skips winding normalization, but both STGeomFromWKB overloads still need their
        // Z/M dimension flags translated from Honua's canonical EWKB high-bit flavor to the
        // ISO/OGC type-code offset SQL Server expects (see SqlServerGeographyWinding's doc
        // comments); WkbSridNormalizer only strips the SRID word and otherwise byte-preserves
        // dimension flags as given, so it runs after the ISO-flavor translation as a final,
        // idempotent SRID-removal pass.
        var wkb = isGeography
            ? WkbSridNormalizer.RemoveEmbeddedSrid(SqlServerGeographyWinding.NormalizeToCcwExterior(filter.Geometry))
            : WkbSridNormalizer.RemoveEmbeddedSrid(SqlServerGeographyWinding.NormalizeToPlainWkb(filter.Geometry));

        var wkbParam = "@p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        parameters.Add(wkb);

        // SQL Server requires the exact stored SRID even for equivalent Web Mercator aliases.
        var srid = mapping.Srid ?? filter.Srid ?? 0;
        var sridLiteral = srid.ToString(CultureInfo.InvariantCulture);

        return isGeography
            ? $"geography::STGeomFromWKB({wkbParam}, {sridLiteral})"
            : $"geometry::STGeomFromWKB({wkbParam}, {sridLiteral})";
    }

    private static void AppendOrderByClause(
        StringBuilder sb,
        SqlServerLayerMapping mapping,
        IReadOnlyList<string> attributeColumns,
        FeatureQuery query)
    {
        if (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty)
        {
            return;
        }

        var clauses = new List<string>(query.OrderBy.Value.Length);
        foreach (var orderBy in query.OrderBy.Value)
        {
            var direction = orderBy.Ascending ? "ASC" : "DESC";
            // Syntax first, so unsafe names keep their identifier error; then the layer allow-list.
            _ = SqlServerIdentifier.QuoteAttribute(orderBy.Field);
            var field = ResolveDeclaredField(mapping, attributeColumns, orderBy.Field, "ORDER BY");
            clauses.Add($"{SqlServerIdentifier.QuoteAttribute(field)} {direction}");
        }

        sb.Append(" ORDER BY ").Append(string.Join(", ", clauses));
        AppendPrimaryKeyTiebreakerIfPaged(sb, mapping, query);
    }

    private static void AppendPrimaryKeyTiebreakerIfPaged(
        StringBuilder sb,
        SqlServerLayerMapping mapping,
        FeatureQuery query)
    {
        if (!IsPaging(query)
            || query.Distinct
            || query.OrderBy is not { IsDefaultOrEmpty: false } orderBy
            || orderBy.Any(clause => string.Equals(clause.Field, mapping.PrimaryKeyColumn, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        sb.Append(", ").Append(mapping.QuotedPrimaryKeyColumn).Append(" ASC");
    }

    private static bool IsPaging(FeatureQuery query)
        => query.Limit.HasValue || query.Offset is > 0;

    private static void AppendDistinctOrderBy(StringBuilder sb, FeatureQuery query, IReadOnlyList<string> projectedAttributes)
    {
        var clauses = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (query.OrderBy.HasValue && !query.OrderBy.Value.IsDefaultOrEmpty)
        {
            foreach (var orderBy in query.OrderBy.Value)
            {
                var match = projectedAttributes.FirstOrDefault(column =>
                    string.Equals(column, orderBy.Field, StringComparison.OrdinalIgnoreCase));
                if (match is null || !seen.Add(match))
                {
                    continue;
                }

                var direction = orderBy.Ascending ? "ASC" : "DESC";
                clauses.Add($"{SqlServerIdentifier.QuoteAttribute(match)} {direction}");
            }
        }

        foreach (var column in projectedAttributes.Where(seen.Add))
        {
            clauses.Add($"{SqlServerIdentifier.QuoteAttribute(column)} ASC");
        }

        sb.Append(" ORDER BY ");
        sb.Append(clauses.Count == 0 ? "[__objectid]" : string.Join(", ", clauses));
    }

    private static void AppendPagination(
        StringBuilder sb,
        SqlServerLayerMapping mapping,
        FeatureQuery query,
        List<object> parameters,
        bool suppressPrimaryKeyTiebreaker = false)
    {
        if (!IsPaging(query) || query.Limit is <= 0)
        {
            return;
        }

        // SQL Server requires ORDER BY before OFFSET / FETCH NEXT. When the caller did not
        // supply one, fall back to the primary key. Caller ORDER BY clauses append the primary
        // key as a tie-breaker in AppendOrderByClause so paged reads stay deterministic.
        // Distinct projections order their selected columns and suppress this fallback
        // because the key is not in that select list.
        if (!suppressPrimaryKeyTiebreaker
            && (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty))
        {
            sb.Append(" ORDER BY ").Append(mapping.QuotedPrimaryKeyColumn);
        }

        var offset = Math.Max(0, query.Offset.GetValueOrDefault(0));
        sb.Append(" OFFSET @p").Append(parameters.Count.ToString(CultureInfo.InvariantCulture)).Append(" ROWS");
        parameters.Add(offset);

        if (query.Limit.HasValue)
        {
            sb.Append(" FETCH NEXT @p").Append(parameters.Count.ToString(CultureInfo.InvariantCulture)).Append(" ROWS ONLY");
            parameters.Add(query.Limit.Value);
        }
    }

    private static string ParseAndParameterizeWhereClause(
        string whereClause,
        SqlServerLayerMapping mapping,
        IReadOnlyList<string> attributeColumns,
        List<object> parameters)
    {
        var rendered = new List<string>();
        foreach (var expression in LegacyWhereClauseParser.Parse(WhereClauseSplitter.SplitOnAnd(whereClause), LegacyWhereGrammar.Warehouse))
        {
            if (expression.Kind == LegacyWhereExpressionKind.True)
            {
                rendered.Add("1=1");
                continue;
            }

            var nullMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.NullCheck)
            {
                var field = nullMatch.Groups["field"].Value;
                _ = SqlServerIdentifier.QuoteAttribute(field);
                field = ResolveDeclaredField(mapping, attributeColumns, field, "WHERE");
                var notToken = nullMatch.Groups["not"].Value;
                var notClause = string.IsNullOrWhiteSpace(notToken) ? string.Empty : "NOT ";
                rendered.Add($"{SqlServerIdentifier.QuoteAttribute(field)} IS {notClause}NULL");
                continue;
            }

            var inMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.In)
            {
                var field = inMatch.Groups["field"].Value;
                _ = SqlServerIdentifier.QuoteAttribute(field);
                field = ResolveDeclaredField(mapping, attributeColumns, field, "WHERE");
                var placeholders = new List<string>();
                foreach (Match valueMatch in LegacyWhereClauseParser.MatchInValues(inMatch.Groups["values"].Value))
                {
                    placeholders.Add("@p" + parameters.Count.ToString(CultureInfo.InvariantCulture));
                    parameters.Add(LegacyWhereClauseParser.ParseValueToken(valueMatch.Value));
                }
                rendered.Add($"{SqlServerIdentifier.QuoteAttribute(field)} IN ({string.Join(", ", placeholders)})");
                continue;
            }

            var compMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.Comparison)
            {
                var field = compMatch.Groups["field"].Value;
                _ = SqlServerIdentifier.QuoteAttribute(field);
                field = ResolveDeclaredField(mapping, attributeColumns, field, "WHERE");
                var op = LegacyWhereClauseParser.NormalizeOperator(compMatch.Groups["op"].Value, LegacyWhereGrammar.Warehouse);
                var value = LegacyWhereClauseParser.ParseValueToken(compMatch.Groups["value"].Value);

                var paramName = "@p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                parameters.Add(value);
                rendered.Add($"{SqlServerIdentifier.QuoteAttribute(field)} {op} {paramName}");
                continue;
            }

            throw new ArgumentException("WHERE clause format not supported.");
        }

        return string.Join(" AND ", rendered);
    }

    // Reject field references that are not declared on the published layer (mirrors the MySQL
    // and DuckDB providers). Without this guard any column of the backing table, including
    // unpublished ones, could be probed through WHERE or ORDER BY, and a typo would surface as
    // a SqlException (HTTP 500) instead of a client error. Returns the declared spelling.
    private static string ResolveDeclaredField(
        SqlServerLayerMapping mapping,
        IReadOnlyList<string> attributeColumns,
        string field,
        string clause)
    {
        if (mapping.PrimaryKeyColumn.Equals(field, StringComparison.OrdinalIgnoreCase))
        {
            return mapping.PrimaryKeyColumn;
        }

        if (mapping.GeometryColumn is { } geometryColumn &&
            geometryColumn.Equals(field, StringComparison.OrdinalIgnoreCase))
        {
            return geometryColumn;
        }

        var declared = attributeColumns.FirstOrDefault(column => column.Equals(field, StringComparison.OrdinalIgnoreCase));
        return declared ?? throw new ArgumentException(
            $"{clause} field '{field}' is not declared on layer {mapping.LayerId}.");
    }

    private static string ResolveTextSearchField(
        SqlServerLayerMapping mapping,
        IReadOnlyList<string> attributeColumns,
        string field)
    {
        _ = SqlServerIdentifier.QuoteAttribute(field);
        var declared = attributeColumns.FirstOrDefault(
            column => column.Equals(field, StringComparison.OrdinalIgnoreCase));
        return declared ?? throw new ArgumentException(
            $"Text search field '{field}' is not declared on layer {mapping.LayerId}.");
    }

}

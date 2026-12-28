// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Oracle.Features.FeatureStore.Services;

internal static partial class OracleFeatureQueryBuilder
{
    internal const string ProviderLabel = "Oracle";

    public static ParameterizedQuery BuildSelectQuery(OracleLayerMapping mapping, FeatureQuery query, IReadOnlyList<string> attributeColumns)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(attributeColumns);
        query = NormalizeConstraints(query, translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(query);
        GuardUnsupportedOutputSrid(mapping, query);

        var sb = new StringBuilder();
        var parameters = new List<object>();
        var resolveColumnName = CreateColumnNameResolver(mapping, attributeColumns);
        var projectedAttributes = ResolveProjectedAttributeColumns(mapping, query, attributeColumns);

        if (query.Distinct)
        {
            // Distinct values are attribute tuples. A real primary key or geometry would
            // make every row unique. Literal 0 keeps the reader contract (non-null id)
            // without uniquifying the DISTINCT projection. The geometry placeholder is an
            // untyped NULL because Oracle rejects LOB expressions in a DISTINCT select list.
            sb.Append("SELECT DISTINCT 0 AS \"__objectid\", NULL AS \"__geometry\"");
            AppendQuotedAttributeColumns(sb, projectedAttributes);
        }
        else
        {
            sb.Append("SELECT ").Append(mapping.QuotedPrimaryKeyColumn).Append(" AS \"__objectid\"");

            sb.Append(", ").Append(BuildGeometryWkbExpression(mapping)).Append(" AS \"__geometry\"");
            AppendQuotedAttributeColumns(sb, projectedAttributes);
        }

        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE 1=1");

        AppendWhereClause(sb, query, parameters, resolveColumnName);
        AppendObjectIdsFilter(sb, mapping, query, parameters);
        AppendSpatialFilter(sb, mapping, query, parameters);
        if (query.Distinct)
        {
            if (IsPaging(query) || query.OrderBy is { IsDefaultOrEmpty: false })
            {
                var strictColumnResolver = CreateColumnNameResolver(mapping, attributeColumns, rejectAmbiguousMatch: true);
                AppendDistinctOrderBy(sb, query, projectedAttributes, strictColumnResolver);
            }
        }
        else
        {
            AppendOrderByClause(sb, query, resolveColumnName);
            AppendPrimaryKeyTiebreakerIfPaged(sb, mapping, query);
        }

        AppendPagination(sb, mapping, query, parameters, suppressPrimaryKeyTiebreaker: query.Distinct);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public static ParameterizedQuery BuildCountQuery(
        OracleLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        query = NormalizeConstraints(query, translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(query);

        var sb = new StringBuilder();
        var parameters = new List<object>();
        var resolveColumnName = CreateColumnNameResolver(mapping, attributeColumns);

        if (!query.Distinct)
        {
            sb.Append("SELECT COUNT(*) FROM ").Append(mapping.QuotedTableReference);
            sb.Append(" WHERE 1=1");

            AppendWhereClause(sb, query, parameters, resolveColumnName);
            AppendObjectIdsFilter(sb, mapping, query, parameters);
            AppendSpatialFilter(sb, mapping, query, parameters);

            return new ParameterizedQuery(sb.ToString(), parameters);
        }

        var projectedAttributes = attributeColumns is null
            ? []
            : ResolveProjectedAttributeColumns(mapping, query, attributeColumns);
        sb.Append("SELECT COUNT(*) FROM (SELECT DISTINCT ");
        if (projectedAttributes.Count == 0)
        {
            sb.Append('1');
        }
        else
        {
            sb.Append(string.Join(", ", projectedAttributes.Select(OracleIdentifier.QuoteAttribute)));
        }

        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE 1=1");

        AppendWhereClause(sb, query, parameters, resolveColumnName);
        AppendObjectIdsFilter(sb, mapping, query, parameters);
        AppendSpatialFilter(sb, mapping, query, parameters);
        sb.Append(") distinct_values");

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public static ParameterizedQuery BuildObjectIdsQuery(
        OracleLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string>? attributeColumns = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        query = NormalizeConstraints(query, translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(query);

        var sb = new StringBuilder();
        var parameters = new List<object>();
        var resolveColumnName = CreateColumnNameResolver(mapping, attributeColumns);

        sb.Append("SELECT ").Append(mapping.QuotedPrimaryKeyColumn).Append(" AS \"__objectid\"");
        sb.Append(" FROM ").Append(mapping.QuotedTableReference);
        sb.Append(" WHERE 1=1");

        AppendWhereClause(sb, query, parameters, resolveColumnName);
        AppendObjectIdsFilter(sb, mapping, query, parameters);
        AppendSpatialFilter(sb, mapping, query, parameters);
        AppendOrderByClause(sb, query, resolveColumnName);
        AppendPrimaryKeyTiebreakerIfPaged(sb, mapping, query);
        AppendPagination(sb, mapping, query, parameters);

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    public static ParameterizedQuery BuildExtentQuery(
        OracleLayerMapping mapping,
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
        var resolveColumnName = CreateColumnNameResolver(mapping, attributeColumns);
        var geometryColumn = mapping.QuotedGeometryColumn!;

        sb.Append("SELECT ");
        sb.Append("SDO_GEOM.SDO_MIN_MBR_ORDINATE(mbr, 1) AS \"min_x\", ");
        sb.Append("SDO_GEOM.SDO_MIN_MBR_ORDINATE(mbr, 2) AS \"min_y\", ");
        sb.Append("SDO_GEOM.SDO_MAX_MBR_ORDINATE(mbr, 1) AS \"max_x\", ");
        sb.Append("SDO_GEOM.SDO_MAX_MBR_ORDINATE(mbr, 2) AS \"max_y\" ");
        sb.Append("FROM (SELECT SDO_AGGR_MBR(").Append(geometryColumn).Append(") AS mbr FROM ");
        sb.Append(mapping.QuotedTableReference);
        sb.Append(" WHERE ").Append(geometryColumn).Append(" IS NOT NULL");

        var effective = NormalizeConstraints(query ?? new FeatureQuery(), translationOfWhere: null, translationProved: false, mapping.PrimaryKeyColumn);
        GuardUnsupportedQueryFeatures(effective);
        GuardUnsupportedOutputSrid(mapping, effective);
        AppendWhereClause(sb, effective, parameters, resolveColumnName);
        AppendObjectIdsFilter(sb, mapping, effective, parameters);
        AppendSpatialFilter(sb, mapping, effective, parameters);

        sb.Append(") t");

        return new ParameterizedQuery(sb.ToString(), parameters);
    }

    private static void GuardUnsupportedQueryFeatures(FeatureQuery query)
    {
        if (query.EnforcedMaskedFields is { IsDefaultOrEmpty: false })
        {
            throw new NotSupportedException(
                "Field masks (EnforcedMaskedFields) are not supported by the Oracle provider. " +
                "Configure field-mask policies only on Postgres layers, or remove the field masks targeting this layer.");
        }

        if (query.TemporalFilter.HasValue)
        {
            throw new NotSupportedException(
                "Temporal filters are not supported by the Oracle provider in this slice. " +
                "Apply temporal filtering in the calling layer or use a PostGIS-backed layer.");
        }

        if (query.VersionContext is { IsDefault: false } version)
        {
            var versionLabel = string.IsNullOrWhiteSpace(version.VersionName)
                ? version.VersionId?.ToString("D", CultureInfo.InvariantCulture) ?? "non-default"
                : version.VersionName;
            throw new NotSupportedException(
                $"Versioned queries (gdbVersion='{versionLabel}') are not supported by the Oracle provider in this slice. " +
                "Query the default version or use a PostGIS-backed layer.");
        }
    }

    private static void GuardUnsupportedOutputSrid(OracleLayerMapping mapping, FeatureQuery query)
    {
        if (query.OutputSrid is not > 0 || string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            return;
        }

        if (mapping.Srid is not > 0)
        {
            throw new NotSupportedException(
                $"Output SRID transforms are not supported by the Oracle provider " +
                $"(layer {mapping.LayerId} has no configured storage SRID, requested {query.OutputSrid.Value}). " +
                "Configure the layer's storage SRID or use a PostGIS-backed layer.");
        }

        if (query.OutputSrid.Value != mapping.Srid.Value)
        {
            throw new NotSupportedException(
                $"Output SRID transforms are not supported by the Oracle provider " +
                $"(layer SRID is {mapping.Srid.Value}, requested {query.OutputSrid.Value}). " +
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

    private static string BuildGeometryWkbExpression(OracleLayerMapping mapping)
    {
        if (string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            return "CAST(NULL AS BLOB)";
        }

        // SDO_UTIL.TO_WKBGEOMETRY emits 2D OGC WKB; any Z/M ordinates on the source geometry
        // are dropped (documented limitation matching other providers).
        return $"SDO_UTIL.TO_WKBGEOMETRY({mapping.QuotedGeometryColumn})";
    }

    private static List<string> ResolveProjectedAttributeColumns(
        OracleLayerMapping mapping,
        FeatureQuery query,
        IReadOnlyList<string> attributeColumns)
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

            var resolveColumnName = CreateColumnNameResolver(
                mapping,
                attributeColumns,
                rejectAmbiguousMatch: true);
            // An outFields name no column declares is left out of the projection, as before.
            var requested = new HashSet<string>(
                requestedOutFields
                    .Where(name => attributeColumns.Any(column => column.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    .Select(resolveColumnName),
                StringComparer.Ordinal);
            columns = attributeColumns.Where(c => requested.Contains(c));
        }

        return columns.ToList();
    }

    private static void AppendQuotedAttributeColumns(StringBuilder sb, IReadOnlyList<string> projectedAttributes)
    {
        foreach (var column in projectedAttributes)
        {
            sb.Append(", ").Append(OracleIdentifier.QuoteAttribute(column));
        }
    }

    private static Func<string, string> CreateColumnNameResolver(
        OracleLayerMapping mapping,
        IReadOnlyList<string>? attributeColumns,
        bool rejectAmbiguousMatch = false)
    {
        // Oracle folds unquoted DDL identifiers to upper-case, whereas protocol requests
        // commonly use lower-case field names. We always quote identifiers to keep the
        // configured physical name exact (including legitimately quoted mixed-case names),
        // so resolve request fields against the catalog's physical names before quoting.
        // Without this step `where=name` becomes `"name"`, which cannot address an
        // unquoted Oracle NAME column and fails with ORA-00904.
        var physicalNames = new List<string>
        {
            mapping.PrimaryKeyColumn
        };

        if (!string.IsNullOrWhiteSpace(mapping.GeometryColumn))
        {
            physicalNames.Add(mapping.GeometryColumn);
        }

        if (attributeColumns is not null)
        {
            physicalNames.AddRange(attributeColumns);
        }

        return requested =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(requested);
            var exactMatch = physicalNames.FirstOrDefault(name =>
                string.Equals(name, requested, StringComparison.Ordinal));
            if (exactMatch is not null)
            {
                return exactMatch;
            }

            string? foldedMatch = null;
            foreach (var physicalName in physicalNames)
            {
                if (!string.Equals(physicalName, requested, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (foldedMatch is not null &&
                    !string.Equals(foldedMatch, physicalName, StringComparison.Ordinal))
                {
                    // Quoted Oracle identifiers may legitimately differ only by case. An
                    // inexact request cannot choose between them without targeting the wrong
                    // physical column. Projection must reject the ambiguity before it can
                    // silently omit both attributes; WHERE leaves the name unresolved so Oracle
                    // still fails closed instead of targeting either physical column.
                    if (rejectAmbiguousMatch)
                    {
                        throw new ArgumentException(
                            $"Oracle field name '{requested}' ambiguously matches case-distinct columns.",
                            nameof(requested));
                    }

                    return requested;
                }

                foldedMatch = physicalName;
            }

            if (foldedMatch is not null || attributeColumns is null)
            {
                return foldedMatch ?? requested;
            }

            // A name that matches no declared column could still address an unpublished
            // physical column once quoted, so it is refused before any SQL is built.
            throw new ArgumentException(
                $"Oracle field name '{requested}' is not declared on layer {mapping.LayerId}.",
                nameof(requested));
        };
    }

    private const int MaxInListItems = 1_000;

    private static void AppendWhereClause(
        StringBuilder sb,
        FeatureQuery query,
        List<object> parameters,
        Func<string, string> resolveColumnName)
    {
        if (query.EnforcedSqlFilter is not null)
        {
            throw new NotSupportedException(
                "Oracle provider does not support EnforcedSqlFilter. Layers with server-enforced " +
                "definition or security filters cannot be served by this provider in this slice.");
        }

        if (query.TextSearch is { } search)
        {
            var predicate = FeatureTextSearchSql.Build(search, field => OracleIdentifier.QuoteAttribute(resolveColumnName(field)), text =>
            {
                var marker = ":p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                parameters.Add(text);
                return marker;
            }, (column, value) => $"INSTR({column}, {value})");
            sb.Append(" AND ").Append(predicate);
        }

        // Only the canonical Where text is consumed here. The shared ISqlFilterTranslator
        // pipeline registers a PostgreSQL translator (FeatureQuery.SqlFilter is therefore
        // Postgres-flavored: JSONB ->> operators, ::casts, ST_* calls). Pasting that through
        // to Oracle would produce invalid SQL, so a translated SqlFilter without a canonical
        // Where is rejected up front rather than masked as an opaque ORA-* failure.
        if (!string.IsNullOrWhiteSpace(query.Where))
        {
            if (query.SqlFilter is not null)
            {
                throw new NotSupportedException(
                    "Oracle cannot safely combine canonical Where text with a translated SqlFilter. " +
                    "Submit the additional constraints through provider-neutral FeatureQuery properties.");
            }

            var parameterized = ParseAndParameterizeWhereClause(query.Where!.Trim(), parameters, resolveColumnName);
            sb.Append(" AND (").Append(parameterized).Append(')');
            return;
        }

        if (query.SqlFilter is not null)
        {
            throw new NotSupportedException(
                "Translated FeatureQuery.SqlFilter fragments are not executable against the Oracle provider in this slice. " +
                "The shared ISqlFilterTranslator pipeline emits Postgres-flavored SQL, which is not valid Oracle SQL. " +
                "Route the request through a protocol path that populates the canonical Where text (FeatureServer 'where'), " +
                "or restrict CQL2/FES/OData $filter usage to providers that register their own ISqlFilterTranslator.");
        }
    }

    private static void AppendObjectIdsFilter(StringBuilder sb, OracleLayerMapping mapping, FeatureQuery query, List<object> parameters)
    {
        if (query.AfterFeatureId is { } afterFeatureId)
        {
            sb.Append(" AND ").Append(mapping.QuotedPrimaryKeyColumn).Append(" > ").Append(":p" + parameters.Count.ToString(CultureInfo.InvariantCulture));
            parameters.Add(afterFeatureId);
        }

        if (!query.ObjectIds.HasValue || query.ObjectIds.Value.IsDefaultOrEmpty)
        {
            return;
        }

        var ids = query.ObjectIds.Value;
        if (ids.Length > 65_000)
        {
            throw new NotSupportedException(
                $"The object id list of {ids.Length.ToString(CultureInfo.InvariantCulture)} values exceeds this provider's parameter limit of 65000.");
        }

        // Oracle 12c-21c rejects IN lists with more than 1,000 expressions (ORA-01795).
        // Chunk larger object id lists into parenthesized OR-joined IN lists of <= 1,000.
        sb.Append(" AND ");
        AppendChunkedInClause(new() { Sql = sb, QuotedColumn = mapping.QuotedPrimaryKeyColumn, Parameters = parameters }, ids.AsSpan());
    }

    private sealed class OracleInClauseTarget
    {
        public required StringBuilder Sql { get; init; }
        public required string QuotedColumn { get; init; }
        public required List<object> Parameters { get; init; }
    }

    private static void AppendChunkedInClause<T>(
        OracleInClauseTarget target,
        ReadOnlySpan<T> values)
    {
        if (values.Length <= MaxInListItems)
        {
            AppendInChunk(target, values);
            return;
        }

        target.Sql.Append('(');
        for (var offset = 0; offset < values.Length; offset += MaxInListItems)
        {
            if (offset > 0)
            {
                target.Sql.Append(" OR ");
            }

            var count = Math.Min(MaxInListItems, values.Length - offset);
            AppendInChunk(target, values.Slice(offset, count));
        }

        target.Sql.Append(')');
    }

    private static void AppendInChunk<T>(
        OracleInClauseTarget target,
        ReadOnlySpan<T> values)
    {
        target.Sql.Append(target.QuotedColumn).Append(" IN (");
        for (var i = 0; i < values.Length; i++)
        {
            if (i > 0)
            {
                target.Sql.Append(", ");
            }

            target.Sql.Append(":p").Append(target.Parameters.Count.ToString(CultureInfo.InvariantCulture));
            target.Parameters.Add(values[i]!);
        }

        target.Sql.Append(')');
    }

    private static void AppendSpatialFilter(StringBuilder sb, OracleLayerMapping mapping, FeatureQuery query, List<object> parameters)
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

        // Reject cross-SRID filters. This slice does not reproject, and comparing a filter in
        // one CRS with a layer in another returns wrong (usually empty or ORA-13xxx) results.
        // Requiring matching SRIDs matches the MySQL provider.
        if (filter.Srid is > 0)
        {
            if (mapping.Srid is not > 0)
            {
                throw new NotSupportedException(
                    $"Oracle provider cannot apply a spatial filter in SRID {filter.Srid.Value} against " +
                    $"layer {mapping.LayerId} because the layer has no configured storage SRID. " +
                    "Configure the layer's storage SRID before querying.");
            }

            if (filter.Srid.Value != mapping.Srid.Value)
            {
                throw new NotSupportedException(
                    $"Oracle provider cannot apply a spatial filter in SRID {filter.Srid.Value} against " +
                    $"layer {mapping.LayerId} stored in SRID {mapping.Srid.Value}. " +
                    "Reproject the filter geometry to the layer CRS before querying.");
            }
        }

        if (WkbSridNormalizer.HasZOrMOrdinates(filter.Geometry))
        {
            throw new NotSupportedException(
                "Oracle spatial filters with Z or M ordinates are not supported; submit a two-dimensional geometry.");
        }

        var geomCol = mapping.QuotedGeometryColumn!;
        var wkbParam = ":p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
        parameters.Add(WkbSridNormalizer.RemoveEmbeddedSrid(filter.Geometry));

        // FROM_WKBGEOMETRY accepts OGC WKB, not EWKB. Strip the embedded SRID and assign the
        // validated layer/filter SRID explicitly so SDO_RELATE never compares an SRID-null
        // geometry with an indexed geometry in a known coordinate system.
        var srid = filter.Srid is > 0 ? filter.Srid.Value : mapping.Srid;
        var filterExpr = BuildFilterGeometryExpression(wkbParam, srid);

        var clause = filter.SpatialRelationship switch
        {
            SpatialRelationship.Intersects =>
                $"SDO_RELATE({geomCol}, {filterExpr}, 'mask=ANYINTERACT') = 'TRUE'",
            SpatialRelationship.EnvelopeIntersects =>
                $"SDO_FILTER({geomCol}, {filterExpr}) = 'TRUE'",
            // Oracle Spatial requires the indexed table column as the first argument to use
            // the MDSYS.SPATIAL_INDEX domain index. In GeoServices/Honua semantics,
            // SpatialRelationship.Within means filter-within-feature (feature contains/covers filter),
            // and Contains means filter-contains-feature (feature inside/coveredby filter).
            SpatialRelationship.Within =>
                $"SDO_RELATE({geomCol}, {filterExpr}, 'mask=CONTAINS+COVERS+EQUAL') = 'TRUE'",
            SpatialRelationship.Contains =>
                $"SDO_RELATE({geomCol}, {filterExpr}, 'mask=INSIDE+COVEREDBY+EQUAL') = 'TRUE'",
            SpatialRelationship.Disjoint =>
                $"NOT (SDO_RELATE({geomCol}, {filterExpr}, 'mask=ANYINTERACT') = 'TRUE')",
            _ => throw new NotSupportedException(
                $"Spatial relationship '{filter.SpatialRelationship}' is not supported by the Oracle provider in this slice.")
        };

        sb.Append(" AND ").Append(clause);
    }

    private static string BuildFilterGeometryExpression(string wkbParam, int? srid)
    {
        var fromWkb = $"SDO_UTIL.FROM_WKBGEOMETRY({wkbParam})";
        if (srid is not > 0)
        {
            return fromWkb;
        }

        // MAKE_2D requires a geometry with more than two dimensions; this WKB is 2D.
        // FROM_WKBGEOMETRY(blob, srid) is 19.25+/26ai only and is missing on 12c through 21c,
        // which this provider supports. Stamp the SRID with the SDO_GEOMETRY constructor.
        // The subquery does not reference the outer row, so Oracle evaluates it once.
        var sridLiteral = srid.Value.ToString(CultureInfo.InvariantCulture);
        return "(SELECT SDO_GEOMETRY(a.geom.SDO_GTYPE, " + sridLiteral
            + ", a.geom.SDO_POINT, a.geom.SDO_ELEM_INFO, a.geom.SDO_ORDINATES) FROM (SELECT "
            + fromWkb + " geom FROM DUAL) a)";
    }

    private static void AppendOrderByClause(StringBuilder sb, FeatureQuery query, Func<string, string> resolveColumnName)
    {
        if (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty)
        {
            return;
        }

        var clauses = new List<string>(query.OrderBy.Value.Length);
        foreach (var orderBy in query.OrderBy.Value)
        {
            var column = resolveColumnName(orderBy.Field);
            var direction = orderBy.Ascending ? "ASC" : "DESC";
            clauses.Add($"{OracleIdentifier.QuoteAttribute(column)} {direction}");
        }

        sb.Append(" ORDER BY ").Append(string.Join(", ", clauses));
    }

    private static void AppendPrimaryKeyTiebreakerIfPaged(
        StringBuilder sb,
        OracleLayerMapping mapping,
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

    private static void AppendDistinctOrderBy(
        StringBuilder sb,
        FeatureQuery query,
        IReadOnlyList<string> projectedAttributes,
        Func<string, string> resolveColumnName)
    {
        var clauses = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (query.OrderBy.HasValue && !query.OrderBy.Value.IsDefaultOrEmpty)
        {
            foreach (var orderBy in query.OrderBy.Value)
            {
                var resolved = resolveColumnName(orderBy.Field);
                var match = projectedAttributes.FirstOrDefault(column =>
                    string.Equals(column, resolved, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(column, orderBy.Field, StringComparison.OrdinalIgnoreCase));
                if (match is null || !seen.Add(match))
                {
                    continue;
                }

                var direction = orderBy.Ascending ? "ASC" : "DESC";
                clauses.Add($"{OracleIdentifier.QuoteAttribute(match)} {direction}");
            }
        }

        foreach (var column in projectedAttributes.Where(seen.Add))
        {
            clauses.Add($"{OracleIdentifier.QuoteAttribute(column)} ASC");
        }

        sb.Append(" ORDER BY ");
        sb.Append(clauses.Count == 0 ? "\"__objectid\"" : string.Join(", ", clauses));
    }

    private static void AppendPagination(
        StringBuilder sb,
        OracleLayerMapping mapping,
        FeatureQuery query,
        List<object> parameters,
        bool suppressPrimaryKeyTiebreaker = false)
    {
        if (!IsPaging(query))
        {
            return;
        }

        // Oracle 12c+ OFFSET / FETCH NEXT requires an ORDER BY. When the caller did not
        // supply one, fall back to the primary key. Caller ORDER BY clauses append the primary
        // key as a tie-breaker so paged reads stay deterministic.
        // Distinct projections order their selected columns and suppress this fallback
        // because the key is not in that select list.
        if (!suppressPrimaryKeyTiebreaker
            && (!query.OrderBy.HasValue || query.OrderBy.Value.IsDefaultOrEmpty))
        {
            sb.Append(" ORDER BY ").Append(mapping.QuotedPrimaryKeyColumn);
        }

        var offset = Math.Max(0, query.Offset.GetValueOrDefault(0));
        sb.Append(" OFFSET :p").Append(parameters.Count.ToString(CultureInfo.InvariantCulture)).Append(" ROWS");
        parameters.Add(offset);

        if (query.Limit.HasValue)
        {
            sb.Append(" FETCH NEXT :p").Append(parameters.Count.ToString(CultureInfo.InvariantCulture)).Append(" ROWS ONLY");
            parameters.Add(Math.Max(0, query.Limit.Value));
        }
    }

    private static string ParseAndParameterizeWhereClause(
        string whereClause,
        List<object> parameters,
        Func<string, string> resolveColumnName)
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
                var field = resolveColumnName(nullMatch.Groups["field"].Value);
                var notToken = nullMatch.Groups["not"].Value;
                var notClause = string.IsNullOrWhiteSpace(notToken) ? string.Empty : "NOT ";
                rendered.Add($"{OracleIdentifier.QuoteAttribute(field)} IS {notClause}NULL");
                continue;
            }

            var inMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.In)
            {
                var field = resolveColumnName(inMatch.Groups["field"].Value);
                var values = new List<object>();
                foreach (Match valueMatch in LegacyWhereClauseParser.MatchInValues(inMatch.Groups["values"].Value))
                {
                    values.Add(LegacyWhereClauseParser.ParseValueToken(valueMatch.Value, LegacyWhereValuePolicy.NumericRequired));
                }

                var inBuilder = new StringBuilder();
                AppendChunkedInClause(new() { Sql = inBuilder, QuotedColumn = OracleIdentifier.QuoteAttribute(field), Parameters = parameters }, CollectionsMarshal.AsSpan(values));
                rendered.Add(inBuilder.ToString());
                continue;
            }

            var compMatch = expression.Match;
            if (expression.Kind == LegacyWhereExpressionKind.Comparison)
            {
                var field = resolveColumnName(compMatch.Groups["field"].Value);
                var op = LegacyWhereClauseParser.NormalizeOperator(compMatch.Groups["op"].Value, LegacyWhereGrammar.Warehouse);
                var value = LegacyWhereClauseParser.ParseValueToken(compMatch.Groups["value"].Value, LegacyWhereValuePolicy.NumericRequired);

                var paramName = ":p" + parameters.Count.ToString(CultureInfo.InvariantCulture);
                parameters.Add(value);
                rendered.Add($"{OracleIdentifier.QuoteAttribute(field)} {op} {paramName}");
                continue;
            }

            throw new ArgumentException("WHERE clause format not supported.");
        }

        return string.Join(" AND ", rendered);
    }

}

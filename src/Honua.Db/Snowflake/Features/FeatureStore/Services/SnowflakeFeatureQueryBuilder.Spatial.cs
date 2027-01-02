// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;

namespace Honua.Db.Snowflake.Features.FeatureStore.Services;

internal static partial class SnowflakeFeatureQueryBuilder
{
    private static void AppendSpatialFilter(SnowflakeQueryContext context)
    {
        if (!context.Query.SpatialFilter.HasValue)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(context.Mapping.GeometryColumn))
        {
            throw new InvalidOperationException(
                $"Layer {context.Mapping.LayerId} has no geometry column configured; spatial filters are not supported.");
        }

        var filter = context.Query.SpatialFilter.Value;
        var clause = filter.SpatialRelationship == SpatialRelationship.EnvelopeIntersects
            ? BuildEnvelopeIntersectsClause(filter, context.Mapping, context.Parameters)
            : BuildSpatialRelationshipClause(filter, context.Mapping, context.Parameters);

        context.Sql.Append(" AND ").Append(clause);
    }

    private static string BuildSpatialRelationshipClause(
        SpatialFilter filter,
        SnowflakeLayerMapping mapping,
        List<object> parameters)
    {
        var geomCol = mapping.QuotedGeometryColumn!;
        var filterExpr = BuildFilterGeometryExpression(filter, mapping, parameters);

        return filter.SpatialRelationship switch
        {
            SpatialRelationship.Intersects =>
                $"ST_INTERSECTS({geomCol}, {filterExpr})",
            // GSR semantics: esriSpatialRelWithin = filter geometry is within feature geometry;
            // esriSpatialRelContains = filter geometry contains feature geometry. Lead with the
            // filter geometry to match the canonical PostGIS reference. Reversing the
            // operands inverts the relationship and returns the wrong (typically empty) result set.
            SpatialRelationship.Within =>
                $"ST_WITHIN({filterExpr}, {geomCol})",
            SpatialRelationship.Contains =>
                $"ST_CONTAINS({filterExpr}, {geomCol})",
            SpatialRelationship.Disjoint =>
                $"ST_DISJOINT({geomCol}, {filterExpr})",
            _ => throw new NotSupportedException(
                $"Spatial relationship '{filter.SpatialRelationship}' is not supported by the Snowflake provider in this slice.")
        };
    }

    private static string BuildEnvelopeIntersectsClause(
        SpatialFilter filter,
        SnowflakeLayerMapping mapping,
        List<object> parameters)
    {
        ValidateSpatialFilterSrid(filter, mapping);

        if (!filter.AntimeridianSplit)
        {
            return BuildSingleEnvelopeIntersectsClause(
                WkbSridNormalizer.RemoveEmbeddedSrid(filter.Geometry),
                mapping,
                parameters);
        }

        var parts = WkbSridNormalizer.ExtractCollectionGeometries(filter.Geometry);
        if (parts is not { Count: > 0 })
        {
            throw new ArgumentException(
                "Antimeridian-split spatial filter geometry must be a valid non-empty WKB geometry collection.");
        }

        if (parts.Count == 1)
        {
            return BuildSingleEnvelopeIntersectsClause(parts[0], mapping, parameters);
        }

        var clauses = new string[parts.Count];
        for (var i = 0; i < parts.Count; i++)
        {
            clauses[i] = BuildSingleEnvelopeIntersectsClause(parts[i], mapping, parameters);
        }

        return $"({string.Join(" OR ", clauses)})";
    }

    private static string BuildSingleEnvelopeIntersectsClause(
        byte[] normalizedWkb,
        SnowflakeLayerMapping mapping,
        List<object> parameters)
    {
        var geomCol = mapping.QuotedGeometryColumn!;
        var filterMinX = AddFilterGeometryParameter(normalizedWkb, mapping, parameters);
        var filterMaxX = AddFilterGeometryParameter(normalizedWkb, mapping, parameters);
        var filterMinY = AddFilterGeometryParameter(normalizedWkb, mapping, parameters);
        var filterMaxY = AddFilterGeometryParameter(normalizedWkb, mapping, parameters);
        return $"(ST_XMAX({geomCol}) >= ST_XMIN({filterMinX})"
            + $" AND ST_XMIN({geomCol}) <= ST_XMAX({filterMaxX})"
            + $" AND ST_YMAX({geomCol}) >= ST_YMIN({filterMinY})"
            + $" AND ST_YMIN({geomCol}) <= ST_YMAX({filterMaxY}))";
    }

    private static string BuildFilterGeometryExpression(SpatialFilter filter, SnowflakeLayerMapping mapping, List<object> parameters)
    {
        ValidateSpatialFilterSrid(filter, mapping);
        return AddFilterGeometryParameter(WkbSridNormalizer.RemoveEmbeddedSrid(filter.Geometry), mapping, parameters);
    }

    private static void ValidateSpatialFilterSrid(SpatialFilter filter, SnowflakeLayerMapping mapping)
    {
        // Snowflake ST_* relationship functions require both operands to share a spatial reference.
        // Mirror the SqlServer/MySQL contract: reject cross-SRID filters with a clear error rather
        // than returning a silently empty result set.
        if (filter.Srid is not > 0)
        {
            return;
        }

        if (mapping.Srid is not > 0)
        {
            throw new NotSupportedException(
                $"Cross-SRID spatial filter is not supported by the Snowflake provider: " +
                $"filter SRID {filter.Srid.Value} cannot be verified because layer {mapping.LayerId} has no configured storage SRID.");
        }

        if (filter.Srid.Value != mapping.Srid.Value)
        {
            throw new NotSupportedException(
                $"Cross-SRID spatial filter is not supported by the Snowflake provider: " +
                $"filter SRID {filter.Srid.Value} differs from layer SRID {mapping.Srid.Value}. " +
                $"Pre-project the filter geometry to SRID {mapping.Srid.Value} before submitting the request.");
        }
    }

    private static string AddFilterGeometryParameter(byte[] normalizedWkb, SnowflakeLayerMapping mapping, List<object> parameters)
    {
        parameters.Add(normalizedWkb);

        if (mapping.GeometryColumnType == SnowflakeGeometryColumnType.Geometry)
        {
            var srid = mapping.Srid is > 0 ? mapping.Srid.Value : 0;
            return $"TO_GEOMETRY(?, {srid.ToString(CultureInfo.InvariantCulture)}, TRUE)";
        }

        // TO_GEOGRAPHY parses a WKB byte string when the trailing argument is true.
        return $"{mapping.SpatialConstructor}(?, TRUE)";
    }
}

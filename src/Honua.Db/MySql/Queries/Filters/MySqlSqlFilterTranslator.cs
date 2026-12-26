// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Exceptions;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql;
using Honua.Db.MySql.Features.Infrastructure;

namespace Honua.Db.MySql.Queries.Filters;

internal sealed class MySqlSqlFilterTranslator : SqlFilterExpressionVisitorBase, ISqlFilterTranslator
{
    private readonly MySqlEngineFlavor _engineFlavor;

    public MySqlSqlFilterTranslator(MySqlEngineFlavor engineFlavor = MySqlEngineFlavor.Mysql)
        : base(MySqlSqlDialect.Instance)
    {
        _engineFlavor = engineFlavor;
    }

    public SqlFragment Translate(FilterExpression filter, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(resource);
        return Translate(filter, FilterTranslationContext.FromResource(resource));
    }

    protected override string TranslateBinary(BinaryExpression binary, FilterTranslationContext context)
    {
        if (binary.Right is ValueList valueList && valueList.Values.Count == 0)
        {
            return binary.Operator switch
            {
                BinaryOperator.In => "FALSE",
                BinaryOperator.NotIn => "TRUE",
                _ => TranslateBinaryWithValues(binary, context)
            };
        }

        return TranslateBinaryWithValues(binary, context);
    }

    private string TranslateBinaryWithValues(BinaryExpression binary, FilterTranslationContext context)
    {
        var left = TranslateExpression(binary.Left, context);
        var right = TranslateExpression(binary.Right, context);

        if (binary.Operator == BinaryOperator.Div)
        {
            return $"TRUNCATE(({left}) / ({right}), 0)";
        }

        var op = binary.Operator switch
        {
            BinaryOperator.And => "AND",
            BinaryOperator.Or => "OR",
            BinaryOperator.Equal => "=",
            BinaryOperator.NotEqual => "<>",
            BinaryOperator.LessThan => "<",
            BinaryOperator.LessThanOrEqual => "<=",
            BinaryOperator.GreaterThan => ">",
            BinaryOperator.GreaterThanOrEqual => ">=",
            BinaryOperator.Like => "LIKE",
            BinaryOperator.NotLike => "NOT LIKE",
            BinaryOperator.In => "IN",
            BinaryOperator.NotIn => "NOT IN",
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Modulo => "%",
            _ => throw MySqlUnsupportedFeature.Create(
                $"Binary operator '{binary.Operator}' is not supported by the MySQL/MariaDB provider.")
        };

        if (binary.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
            return $"({left} {op} {right})";
        }

        if (binary.Operator is BinaryOperator.Add or BinaryOperator.Subtract or
            BinaryOperator.Multiply or BinaryOperator.Divide or BinaryOperator.Modulo)
        {
            return $"({left} {op} {right})";
        }

        return $"{left} {op} {right}";
    }

    protected override string TranslateUnary(UnaryExpression unary, FilterTranslationContext context)
    {
        var operand = TranslateExpression(unary.Operand, context);

        return unary.Operator switch
        {
            UnaryOperator.Not => $"NOT ({operand})",
            UnaryOperator.IsNull => $"{operand} IS NULL",
            UnaryOperator.IsNotNull => $"{operand} IS NOT NULL",
            UnaryOperator.Negate => $"-({operand})",
            _ => throw MySqlUnsupportedFeature.Create(
                $"Unary operator '{unary.Operator}' is not supported by the MySQL/MariaDB provider.")
        };
    }

    protected override string TranslateProperty(PropertyReference property, FilterTranslationContext context)
    {
        var field = context.TryGetField(property.PropertyName);

        if (field is not null)
        {
            return MySqlIdentifier.Quote(field.Value.Name);
        }

        // No matching field. Geometry aliases (geom/shape/geometry) resolve to the
        // resource's configured geometry column so predicates such as `geom IS NOT NULL`
        // keep working when the backing column has a non-default name. This mirrors the
        // alias handling in TranslateGeometryExpression so attribute and spatial paths agree.
        if (IsGeometryAlias(property.PropertyName))
        {
            return GetGeometryColumnExpression(context);
        }

        throw UnknownFilterFieldException.ForProperty(property.PropertyName);
    }

    protected override string TranslateSpatial(SpatialPredicate spatial, FilterTranslationContext context)
    {
        var left = TranslateGeometryExpression(spatial.Left, context);
        var right = TranslateGeometryExpression(spatial.Right, context);

        return spatial.Operator switch
        {
            // Refer to MySqlFeatureQueryBuilder.Spatial for the same predicate→function mapping
            // applied to FeatureQuery.SpatialFilter; both paths use identical MySQL functions.
            // Wrap the conjunction so outer comparisons or negations (e.g. `= FALSE`) bind to
            // the whole spatial predicate rather than only ST_Intersects.
            SpatialOperator.Intersects => $"(MBRIntersects({left}, {right}) AND ST_Intersects({left}, {right}))",
            SpatialOperator.Contains => $"ST_Contains({left}, {right})",
            SpatialOperator.Within => $"ST_Within({left}, {right})",
            SpatialOperator.Crosses => $"ST_Crosses({left}, {right})",
            SpatialOperator.Touches => $"ST_Touches({left}, {right})",
            SpatialOperator.Overlaps => $"ST_Overlaps({left}, {right})",
            SpatialOperator.Disjoint => $"ST_Disjoint({left}, {right})",
            SpatialOperator.Equals => $"ST_Equals({left}, {right})",
            _ => throw MySqlUnsupportedFeature.Create(
                $"Spatial operator '{spatial.Operator}' is not supported by the MySQL/MariaDB provider.")
        };
    }

    protected override string TranslateSpatialDistance(SpatialDistancePredicate spatial, FilterTranslationContext context)
    {
        // ST_Distance_Sphere expects WGS84 point geometries; on polygons or lines it would
        // silently degrade to centroid math. The MySqlFeatureQueryBuilder distance path
        // applies the same point-only guard against FeatureQuery.SpatialFilter — the
        // CQL2 translator must enforce the same contract so OGC API Features / OData
        // distance predicates against non-point layers fail loudly instead of returning
        // misleading results.
        if (context.GeometryType is not GeometryType.Point and not GeometryType.MultiPoint)
        {
            throw MySqlUnsupportedFeature.Create(
                $"Distance spatial filters are only supported for point layers in the MySQL/MariaDB provider " +
                $"(layer geometry is {context.GeometryType}). ST_Distance_Sphere expects point geometries.");
        }

        // Mirror the MySqlFeatureQueryBuilder.Spatial SRID guard: ST_Distance_Sphere is
        // documented for EPSG:4326 / SRID 0 only. Projected SRSes raise
        // ER_INVALID_GIS_DATA at the engine; other geographic SRSes use a different
        // mean radius. Reject up front so the CQL2 / OGC API Features filter path fails
        // with the same descriptive contract as the FeatureQuery.SpatialFilter path.
        if (!MySqlSpatialSql.IsDistanceSphereCompatibleSrid(context.Wkid))
        {
            throw MySqlUnsupportedFeature.Create(
                $"Distance spatial filters require the layer SRID to be EPSG:4326 or SRID 0 in the MySQL/MariaDB provider " +
                $"(layer SRID is {context.Wkid}). ST_Distance_Sphere is documented as a WGS84 spherical approximation; " +
                $"pre-project the layer to EPSG:4326 before issuing distance filters.");
        }

        var left = TranslateGeometryExpression(spatial.Left, context);
        var right = TranslateGeometryExpression(spatial.Right, context);
        var distance = TranslateExpression(spatial.Distance, context);

        var geodesic = MySqlSpatialSql.GeodesicDistance(left, right, context.Wkid, _engineFlavor);
        return spatial.Operator switch
        {
            SpatialOperator.DWithin => $"{geodesic} <= {distance}",
            SpatialOperator.Beyond => $"{geodesic} > {distance}",
            _ => throw MySqlUnsupportedFeature.Create(
                $"Spatial distance operator '{spatial.Operator}' is not supported by the MySQL/MariaDB provider.")
        };
    }

    private string TranslateGeometryExpression(FilterExpression expression, FilterTranslationContext context)
    {
        switch (expression)
        {
            case GeometryLiteral geometry:
                {
                    if (geometry.Srid != 0 && geometry.Srid != context.Wkid)
                    {
                        throw MySqlUnsupportedFeature.Create(
                            $"Cross-SRID geometry literals are not supported by the MySQL/MariaDB provider " +
                            $"(layer SRID is {context.Wkid}, literal SRID is {geometry.Srid}). " +
                            $"Pre-project geometries to the layer SRID before filtering.");
                    }

                    if (WkbSridNormalizer.HasZOrMOrdinates(geometry.Wkb))
                    {
                        throw MySqlUnsupportedFeature.Create(
                            "Z/M-dimensioned spatial filter geometries are not supported by the MySQL/MariaDB " +
                            "provider. MySQL/MariaDB GIS types are 2D-only; pre-flatten the filter geometry to " +
                            "X/Y before querying.");
                    }

                    var wkbParam = AddParameter(WkbSridNormalizer.RemoveEmbeddedSrid(geometry.Wkb));
                    return MySqlSpatialSql.GeomFromWkb(wkbParam, context.Wkid, _engineFlavor);
                }
            case PropertyReference property:
                {
                    var field = context.TryGetField(property.PropertyName);

                    if (field is null)
                    {
                        if (IsGeometryAlias(property.PropertyName))
                        {
                            return GetGeometryColumnExpression(context);
                        }

                        throw UnknownFilterFieldException.ForProperty(property.PropertyName);
                    }

                    if (!field.Value.IsGeometry)
                    {
                        throw new ArgumentException($"Field '{property.PropertyName}' is not a geometry field");
                    }

                    return GetGeometryColumnExpression(context);
                }
            default:
                throw MySqlUnsupportedFeature.Create(
                    $"Geometry expression '{expression.GetType().Name}' is not supported by the MySQL/MariaDB provider.");
        }
    }

    // TranslateValueList is inherited from SqlFilterExpressionVisitorBase — the MySQL
    // form was identical to the base ($"({join})").

    private static string GetGeometryColumnExpression(FilterTranslationContext context)
    {
        var geomField = context.GeometryColumnName ?? "geometry";
        return MySqlIdentifier.Quote(geomField);
    }

    private static bool IsGeometryAlias(string propertyName)
        => propertyName.Equals("geom", StringComparison.OrdinalIgnoreCase) ||
           propertyName.Equals("shape", StringComparison.OrdinalIgnoreCase) ||
           propertyName.Equals("geometry", StringComparison.OrdinalIgnoreCase);
}

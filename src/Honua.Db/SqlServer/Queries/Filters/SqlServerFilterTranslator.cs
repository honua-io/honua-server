// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.SqlServer.Features.FeatureStore.Services;

namespace Honua.Db.SqlServer.Queries.Filters;

internal sealed class SqlServerFilterTranslator(SqlServerLayerMapping? mapping = null)
    : SqlFilterExpressionVisitorBase(SqlServerSqlDialect.Instance), ISqlFilterTranslator
{
    public SqlFragment Translate(FilterExpression filter, MetadataV2Object resource)
        => Translate(filter, FilterTranslationContext.FromResource(resource));

    protected override string TranslateBinary(BinaryExpression binary, FilterTranslationContext context)
    {
        if (binary.Right is ValueList { Values.Count: 0 })
        {
            return binary.Operator switch
            {
                BinaryOperator.In => "(1 = 0)",
                BinaryOperator.NotIn => "(1 = 1)",
                _ => throw new NotSupportedException("Empty value list in SQL Server filter.")
            };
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
            BinaryOperator.In => "IN",
            BinaryOperator.NotIn => "NOT IN",
            BinaryOperator.Like => "LIKE",
            BinaryOperator.NotLike => "NOT LIKE",
            BinaryOperator.Add => "+",
            BinaryOperator.Subtract => "-",
            BinaryOperator.Multiply => "*",
            BinaryOperator.Divide => "/",
            BinaryOperator.Modulo => "%",
            _ => throw new NotSupportedException($"Unsupported SQL Server binary operator '{binary.Operator}'.")
        };
        var left = TranslateExpression(binary.Left, context);
        var right = TranslateExpression(binary.Right, context);
        if (binary.Operator is BinaryOperator.Like or BinaryOperator.NotLike)
        {
            // Canonical LIKE treats brackets literally. SQL Server also recognizes bracket classes.
            right = $"REPLACE({right}, N'[', N'[[]')";
            left = $"{left} COLLATE Latin1_General_100_BIN2";
        }
        return $"({left} {op} {right})";
    }

    protected override string TranslateUnary(UnaryExpression unary, FilterTranslationContext context)
    {
        var operand = TranslateExpression(unary.Operand, context);
        return unary.Operator switch
        {
            UnaryOperator.Not => $"(NOT ({operand}))",
            UnaryOperator.IsNull => $"({operand} IS NULL)",
            UnaryOperator.IsNotNull => $"({operand} IS NOT NULL)",
            UnaryOperator.Negate => $"(-({operand}))",
            _ => throw new NotSupportedException($"Unsupported SQL Server unary operator '{unary.Operator}'.")
        };
    }

    protected override string TranslateProperty(PropertyReference property, FilterTranslationContext context)
    {
        var field = context.TryGetField(property.PropertyName)
            ?? throw UnknownFilterFieldException.ForProperty(property.PropertyName);
        var name = field.IsPrimaryKey ? mapping?.PrimaryKeyColumn : field.IsGeometry ? mapping?.GeometryColumn : null;
        return SqlServerIdentifier.QuoteAttribute(name ?? field.Name);
    }

    private string GeometryOperand(FilterExpression operand, FilterTranslationContext context)
    {
        if (operand is PropertyReference property && context.TryGetField(property.PropertyName) is { IsGeometry: true })
        {
            return TranslateProperty(property, context);
        }
        var srid = mapping?.Srid ?? context.Wkid;
        if (operand is not GeometryLiteral geometry || (geometry.Srid != 0 && geometry.Srid != srid))
        {
            throw new NotSupportedException("SQL Server spatial filters require a geometry in the layer's coordinate reference system.");
        }
        var geography = mapping?.GeometryColumnType == SqlServerGeometryColumnType.Geography;
        var binary = geography ? SqlServerGeographyWinding.NormalizeToCcwExterior(geometry.Wkb)
            : SqlServerGeographyWinding.NormalizeToPlainWkb(geometry.Wkb);
        var value = AddParameter(WkbSridNormalizer.RemoveEmbeddedSrid(binary));
        return $"{(geography ? "geography" : "geometry")}::STGeomFromWKB({value}, {AddParameter(srid)})";
    }

    protected override string TranslateSpatial(SpatialPredicate spatial, FilterTranslationContext context)
    {
        if (spatial.Geodesic && mapping?.GeometryColumnType != SqlServerGeometryColumnType.Geography)
        {
            throw new NotSupportedException("Geodesic SQL Server filters require a geography column.");
        }
        var method = spatial.Operator switch
        {
            SpatialOperator.Intersects => "STIntersects",
            SpatialOperator.Contains => "STContains",
            SpatialOperator.Within => "STWithin",
            SpatialOperator.Crosses => "STCrosses",
            SpatialOperator.Touches => "STTouches",
            SpatialOperator.Overlaps => "STOverlaps",
            SpatialOperator.Disjoint => "STDisjoint",
            SpatialOperator.Equals => "STEquals",
            _ => throw new NotSupportedException($"Unsupported SQL Server spatial operator '{spatial.Operator}'.")
        };
        return $"({GeometryOperand(spatial.Left, context)}.{method}({GeometryOperand(spatial.Right, context)}) = 1)";
    }

    protected override string TranslateSpatialDistance(SpatialDistancePredicate spatial, FilterTranslationContext context)
    {
        if ((spatial.Geodesic || spatial.DistanceInMeters) &&
            (mapping?.GeometryColumnType != SqlServerGeometryColumnType.Geography || (mapping.Srid ?? context.Wkid) != 4326))
        {
            throw new NotSupportedException("SQL Server geodesic or metre-based distance filters require WGS84 geography.");
        }
        var comparison = spatial.Operator switch
        {
            SpatialOperator.DWithin => "<=",
            SpatialOperator.Beyond => ">",
            _ => throw new NotSupportedException($"Unsupported SQL Server distance operator '{spatial.Operator}'.")
        };
        return $"({GeometryOperand(spatial.Left, context)}.STDistance({GeometryOperand(spatial.Right, context)}) {comparison} {TranslateExpression(spatial.Distance, context)})";
    }
}

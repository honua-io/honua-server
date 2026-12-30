// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Databricks.Queries.Filters;

internal sealed class DatabricksSqlFilterTranslator : SqlFilterExpressionVisitorBase, ISqlFilterTranslator
{
    public DatabricksSqlFilterTranslator()
        : base(DatabricksSqlDialect.Instance)
    {
    }

    public SqlFragment Translate(FilterExpression filter, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(resource);
        return Translate(filter, FilterTranslationContext.FromResource(resource));
    }

    protected override string TranslateBinary(BinaryExpression binary, FilterTranslationContext context)
    {
        // Empty IN/NOT IN lists short-circuit to constant predicates (mirrors the other
        // SQL translators) so the warehouse never sees an invalid empty parenthesis group.
        if (binary.Right is ValueList { Values.Count: 0 })
        {
            return binary.Operator switch
            {
                BinaryOperator.In => "FALSE",
                BinaryOperator.NotIn => "TRUE",
                _ => TranslateBinaryWithValues(binary, context),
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

        var op = TryMapStandardBinaryOperator(binary.Operator)
            ?? throw new NotSupportedException(
                $"Binary operator '{binary.Operator}' is not supported by the Databricks provider.");
        return binary.Operator is BinaryOperator.And or BinaryOperator.Or
            or BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply
            or BinaryOperator.Divide or BinaryOperator.Modulo
            ? $"({left} {op} {right})"
            : $"{WrapPredicateOperand(binary.Left, left)} {op} {WrapPredicateOperand(binary.Right, right)}";
    }

    protected override string TranslateUnary(UnaryExpression unary, FilterTranslationContext context)
    {
        var operand = TranslateExpression(unary.Operand, context);

        return unary.Operator switch
        {
            UnaryOperator.Not => $"NOT ({operand})",
            UnaryOperator.IsNull => $"{WrapPredicateOperand(unary.Operand, operand)} IS NULL",
            UnaryOperator.IsNotNull => $"{WrapPredicateOperand(unary.Operand, operand)} IS NOT NULL",
            UnaryOperator.Negate => $"-({operand})",
            _ => throw new NotSupportedException(
                $"Unary operator '{unary.Operator}' is not supported by the Databricks provider."),
        };
    }

    protected override string TranslateProperty(PropertyReference property, FilterTranslationContext context)
    {
        var field = context.TryGetField(property.PropertyName);
        if (field is not null)
        {
            return Dialect.QuoteIdentifier(field.Value.Name);
        }

        if (IsGeometryAlias(property.PropertyName) && context.GeometryColumnName is { Length: > 0 } geom)
        {
            return Dialect.QuoteIdentifier(geom);
        }

        throw UnknownFilterFieldException.ForProperty(property.PropertyName);
    }

    protected override string TranslateSpatial(SpatialPredicate spatial, FilterTranslationContext context)
    {
        if (spatial.Geodesic)
        {
            throw new NotSupportedException(
                "Geodesic spatial predicates are not supported by the Databricks provider.");
        }

        var left = TranslateGeometryExpression(spatial.Left, context);
        var right = TranslateGeometryExpression(spatial.Right, context);

        // One operator table for CQL predicates and FeatureServer geometry= filters.
        // ST_* availability depends on the DBSQL runtime; see the provider docs.
        return FormatSpatialPredicate(spatial.Operator, left, right);
    }

    internal static string FormatSpatialPredicate(SpatialOperator op, string left, string right) => op switch
    {
        SpatialOperator.Intersects => $"st_intersects({left}, {right})",
        SpatialOperator.Contains => $"st_contains({left}, {right})",
        SpatialOperator.Within => $"st_within({left}, {right})",
        SpatialOperator.Crosses => $"st_crosses({left}, {right})",
        SpatialOperator.Touches => $"st_touches({left}, {right})",
        SpatialOperator.Overlaps => $"st_overlaps({left}, {right})",
        SpatialOperator.Disjoint => $"st_disjoint({left}, {right})",
        SpatialOperator.Equals => $"st_equals({left}, {right})",
        _ => throw new NotSupportedException(
            $"Spatial operator '{op}' is not supported by the Databricks provider."),
    };

    protected override string TranslateSpatialDistance(SpatialDistancePredicate spatial, FilterTranslationContext context)
        => throw new NotSupportedException(
            "Distance spatial filters are not supported by the Databricks provider in this slice.");

    private string TranslateGeometryExpression(FilterExpression expression, FilterTranslationContext context)
    {
        switch (expression)
        {
            case GeometryLiteral geometry:
                {
                    if (geometry.Srid != 0 && geometry.Srid != context.Wkid)
                    {
                        throw new NotSupportedException(
                            $"Cross-SRID geometry literals are not supported by the Databricks provider " +
                            $"(layer SRID is {context.Wkid}, literal SRID is {geometry.Srid}). " +
                            $"Pre-project geometries to the layer SRID before filtering.");
                    }

                    // Strip any embedded EWKB SRID flag before binding as hex and pass the resolved
                    // SRID explicitly to st_geomfromwkb so Databricks matches the layer CRS.
                    var srid = geometry.Srid != 0 ? geometry.Srid : context.Wkid;
                    var wkb = WkbSridNormalizer.RemoveEmbeddedSrid(geometry.Wkb);
                    var hex = Convert.ToHexString(wkb);
                    var marker = AddParameter(hex);
                    return $"st_geomfromwkb(unhex({marker}), {srid.ToString(CultureInfo.InvariantCulture)})";
                }

            case PropertyReference property:
                {
                    var field = context.TryGetField(property.PropertyName);
                    if (field is { IsGeometry: true })
                    {
                        return Dialect.QuoteIdentifier(field.Value.Name);
                    }

                    if (field is null && IsGeometryAlias(property.PropertyName) && context.GeometryColumnName is { Length: > 0 } geom)
                    {
                        return Dialect.QuoteIdentifier(geom);
                    }

                    if (field is null)
                    {
                        throw UnknownFilterFieldException.ForProperty(property.PropertyName);
                    }

                    throw new ArgumentException($"Field '{property.PropertyName}' is not a geometry field.");
                }

            default:
                throw new NotSupportedException(
                    $"Geometry expression '{expression.GetType().Name}' is not supported by the Databricks provider.");
        }
    }

    private static bool IsGeometryAlias(string propertyName)
        => propertyName.Equals("geom", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("shape", StringComparison.OrdinalIgnoreCase)
            || propertyName.Equals("geometry", StringComparison.OrdinalIgnoreCase);
}

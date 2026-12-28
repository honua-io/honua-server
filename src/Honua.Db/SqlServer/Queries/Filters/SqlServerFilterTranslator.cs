// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.SqlServer.Features.FeatureStore.Services;

namespace Honua.Db.SqlServer.Queries.Filters;

internal sealed class SqlServerFilterTranslator(SqlServerLayerMapping? mapping = null)
    : SqlFilterExpressionVisitorBase(SqlServerSqlDialect.Instance), ISqlFilterTranslator
{
    internal const int MaxParameters = 2_000;

    private int _parameterCount;

    public SqlFragment Translate(FilterExpression filter, MetadataV2Object resource)
        => Translate(filter, FilterTranslationContext.FromResource(resource));

    protected override void ValidateFilterBeforeTranslate(FilterExpression filter)
        => _parameterCount = 0;

    protected override string TranslateLiteral(Literal literal)
    {
        ArgumentNullException.ThrowIfNull(literal);
        return literal.Type == LiteralType.Null ? "NULL" : AddBoundedParameter(literal.Value);
    }

    protected override string TranslateBinary(BinaryExpression binary, FilterTranslationContext context)
    {
        if (binary.Right is ValueList { Values.Count: 0 })
        {
            return TranslateEmptyList(binary.Operator);
        }

        var left = TranslateExpression(binary.Left, context);
        if (binary.Operator == BinaryOperator.Div)
        {
            var divisor = TranslateExpression(binary.Right, context);
            return $"ROUND(({left}) / ({divisor}), 0, 1)";
        }

        var op = OperatorToken(binary.Operator);
        if (binary.Operator is BinaryOperator.Like or BinaryOperator.NotLike)
        {
            // Brackets are literal in canonical LIKE. A final non-space keeps trailing blanks significant.
            var pattern = TranslateExpression(binary.Right, context);
            return $"({TerminatedText(left)} {op} {TerminatedText($"REPLACE({pattern}, N'[', N'[[]')")})";
        }
        if (binary.Right is ValueList values && IsText(binary.Left, context))
        {
            var members = values.Values.Select(value => TerminatedText(TranslateExpression(value, context)));
            return $"({TerminatedText(left)} {op} ({string.Join(", ", members)}))";
        }

        var right = TranslateExpression(binary.Right, context);
        if (IsText(binary.Left, context) || IsText(binary.Right, context))
        {
            return TranslateTextComparison((left, op, right), binary.Operator);
        }
        return $"({left} {op} {right})";
    }

    private static string TranslateTextComparison((string Left, string Op, string Right) args, BinaryOperator operatorKind)
        => operatorKind switch
        {
            BinaryOperator.Equal or BinaryOperator.NotEqual =>
                $"({TerminatedText(args.Left)} {args.Op} {TerminatedText(args.Right)})",
            BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual
                or BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual =>
                TranslateTextOrder(args.Left, args.Op, args.Right),
            _ => $"({args.Left} {args.Op} {args.Right})"
        };

    private static string TranslateEmptyList(BinaryOperator op) => op switch
    {
        BinaryOperator.In => "(1 = 0)",
        BinaryOperator.NotIn => "(1 = 1)",
        _ => throw new NotSupportedException("Empty value list in SQL Server filter.")
    };

    private static bool IsText(FilterExpression expression, FilterTranslationContext context) => expression switch
    {
        PropertyReference property => context.TryGetField(property.PropertyName)?.Type == MetadataV2FieldType.String,
        Literal { Value: string } => true,
        FunctionCall => true, // The only supported scalar functions are LOWER and CASEI.
        _ => false
    };

    private static string OrdinalText(string sql) => $"CONVERT(nvarchar(max), {sql}) COLLATE Latin1_General_100_BIN2";

    private static string TerminatedText(string sql) => $"({OrdinalText(sql)} + NCHAR(1))";

    private static string TranslateTextOrder(string left, string op, string right)
    {
        // SQL Server pads unequal-length strings before comparison. Compare equal-length UTF-16
        // prefixes under BIN2, then use their original byte lengths to order a proper prefix first.
        return $"""
            ((SELECT CASE WHEN a < b THEN -1 WHEN a > b THEN 1
                          WHEN a = b THEN SIGN(DATALENGTH(l) - DATALENGTH(r)) END
              FROM (VALUES ({OrdinalText(left)}, {OrdinalText(right)})) AS operands(l, r)
              CROSS APPLY (VALUES (CASE WHEN DATALENGTH(l) < DATALENGTH(r)
                                        THEN DATALENGTH(l) ELSE DATALENGTH(r) END / 2)) AS common(units)
              CROSS APPLY (VALUES (LEFT(l, units), LEFT(r, units))) AS prefixes(a, b)) {op} 0)
            """;
    }

    private static string OperatorToken(BinaryOperator op) => op switch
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
        _ => throw new NotSupportedException($"Unsupported SQL Server binary operator '{op}'.")
    };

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
        if (operand is not GeometryLiteral geometry
            || (geometry.Srid != 0
                && SpatialReferenceExtensions.NormalizeWebMercatorSrid(geometry.Srid)
                    != SpatialReferenceExtensions.NormalizeWebMercatorSrid(srid)))
        {
            throw new NotSupportedException("SQL Server spatial filters require a geometry in the layer's coordinate reference system.");
        }
        var geography = mapping?.GeometryColumnType == SqlServerGeometryColumnType.Geography;
        var binary = geography ? SqlServerGeographyWinding.NormalizeToCcwExterior(geometry.Wkb)
            : SqlServerGeographyWinding.NormalizeToPlainWkb(geometry.Wkb);
        var value = AddBoundedParameter(WkbSridNormalizer.RemoveEmbeddedSrid(binary));
        return $"{(geography ? "geography" : "geometry")}::STGeomFromWKB({value}, {AddBoundedParameter(srid)})";
    }

    private string AddBoundedParameter(object? value)
    {
        if (_parameterCount >= MaxParameters)
        {
            throw new NotSupportedException(
                $"SQL Server filter exceeds the provider parameter limit of {MaxParameters} parameters (SQL Server allows at most 2,100 per command).");
        }

        _parameterCount++;
        return AddParameter(value);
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

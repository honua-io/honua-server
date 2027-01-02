// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Queries.Filters;

internal partial class PostgresSqlFilterTranslator
{
    private static bool SupportsExactTemporalComparison(BinaryOperator op) => op is
        BinaryOperator.Equal or BinaryOperator.NotEqual or
        BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual or
        BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual or
        BinaryOperator.In or BinaryOperator.NotIn;

    private void ValidateExactTemporalBinaryOperator(BinaryExpression binary, FilterTranslationContext context)
    {
        if (SupportsExactTemporalComparison(binary.Operator)
            || binary.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
            return;
        }

        var leftType = GetExactTemporalFieldType(binary.Left, context);
        var rightType = GetExactTemporalFieldType(binary.Right, context);
        if (leftType is null && rightType is null)
        {
            return;
        }

        if (binary.Operator is BinaryOperator.Like or BinaryOperator.NotLike)
        {
            throw new ArgumentException("Exact temporal fields do not support LIKE comparisons.");
        }

        ValidateExactTemporalArithmetic(binary, (leftType, rightType), context);
    }

    private static void ValidateExactTemporalArithmetic(
        BinaryExpression binary,
        (MetadataV2FieldType? Left, MetadataV2FieldType? Right) types,
        FilterTranslationContext context)
    {
        if (binary.Operator == BinaryOperator.Add)
        {
            var validAdd = (types.Left is not null && types.Right is null && IsInterval(binary.Right, context))
                || (types.Right is not null && types.Left is null && IsInterval(binary.Left, context));
            if (!validAdd)
            {
                throw new ArgumentException("Exact temporal addition requires an INTERVAL operand.");
            }
            return;
        }

        if (binary.Operator == BinaryOperator.Subtract)
        {
            var validSub = (types.Left is { } lt && (IsInterval(binary.Right, context) || IsCompatibleSubtractOperand(lt, binary.Right, context)))
                || (types.Left is null && types.Right is { } rt && IsCompatibleSubtractOperand(rt, binary.Left, context));
            if (!validSub)
            {
                throw new ArgumentException("Exact temporal subtraction requires an INTERVAL or compatible temporal operand.");
            }
            return;
        }

        throw new ArgumentException($"Operator '{binary.Operator}' is not supported for exact temporal fields.");
    }

    private string TranslateExactOperand(FilterExpression operand, FilterExpression other, FilterTranslationContext context)
    {
        if (GetExactTemporalFieldType(other, context) is { } otherType)
        {
            return TranslateAgainstExactTemporal(operand, (other, otherType), context);
        }

        return operand is PropertyReference exactProperty
            && TranslateExactPropertyOrNull(exactProperty, context) is { } exactSql
            ? exactSql
            : TranslateExpression(operand, context);
    }

    private string TranslateAgainstExactTemporal(
        FilterExpression operand,
        (FilterExpression Expression, MetadataV2FieldType Type) other,
        FilterTranslationContext context)
    {
        if (operand is ValueList list)
        {
            return $"({string.Join(", ", list.Values.Select(value => TranslateExactOperand(value, other.Expression, context)))})";
        }

        if (GetExactTemporalFieldType(operand, context) is { } operandType)
        {
            return operandType == other.Type
                ? TranslateExactPropertySql((PropertyReference)operand, context)
                : throw new ArgumentException("Time-only fields cannot be compared with date or timestamp expressions.");
        }

        return other.Type == MetadataV2FieldType.Time
            ? TranslateOppositeTimeOperand(operand, context)
            : TranslateOppositeTimestampOffsetOperand(operand, context);
    }

    private string TranslateOppositeTimeOperand(FilterExpression operand, FilterTranslationContext context)
    {
        var kind = ClassifyTemporal(operand, context);
        if (kind is ComparisonTemporalKind.Date or ComparisonTemporalKind.Timestamp)
        {
            throw new ArgumentException("Time-only fields cannot be compared with date or timestamp expressions.");
        }

        if (operand is Literal { Value: not null } literal)
        {
            return TranslateExactLiteral(MetadataV2FieldType.Time, literal);
        }

        return kind == ComparisonTemporalKind.Time
            ? $"EXTRACT(EPOCH FROM ({TranslateExpression(operand, context)})::time)"
            : TranslateExpression(operand, context);
    }

    private string TranslateOppositeTimestampOffsetOperand(FilterExpression operand, FilterTranslationContext context)
    {
        var kind = ClassifyTemporal(operand, context);
        if (kind == ComparisonTemporalKind.Time)
        {
            throw new ArgumentException("Time-only fields cannot be compared with date or timestamp expressions.");
        }

        if (operand is Literal { Value: not null } literal)
        {
            return TranslateExactLiteral(MetadataV2FieldType.TimestampOffset, literal);
        }

        return kind is ComparisonTemporalKind.Date or ComparisonTemporalKind.Timestamp
            ? $"EXTRACT(EPOCH FROM ({TranslateExpression(operand, context)})::timestamptz)"
            : TranslateExpression(operand, context);
    }

    private string TranslateExactLiteral(MetadataV2FieldType type, Literal literal)
    {
        var seconds = (type, literal.Value) switch
        {
            (MetadataV2FieldType.TimestampOffset, DateTimeOffset timestamp) =>
                (timestamp.UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / (decimal)TimeSpan.TicksPerSecond,
            (MetadataV2FieldType.TimestampOffset, string text) =>
                (ExactAttributeValues.ParseTimestampOffset(text).UtcTicks - DateTimeOffset.UnixEpoch.Ticks) / (decimal)TimeSpan.TicksPerSecond,
            (MetadataV2FieldType.Time, TimeOnly time) => time.Ticks / (decimal)TimeSpan.TicksPerSecond,
            (MetadataV2FieldType.Time, string text) => ExactAttributeValues.ParseTime(text).Ticks / (decimal)TimeSpan.TicksPerSecond,
            _ => throw new ArgumentException("Exact temporal comparisons require a matching temporal literal.")
        };
        return AddParameter(seconds);
    }

    private MetadataV2FieldType? GetExactTemporalFieldType(FilterExpression expression, FilterTranslationContext context)
        => _useJsonAttributes
            && expression is PropertyReference property
            && context.TryGetField(property.PropertyName)?.Type is { } fieldType
            && fieldType is MetadataV2FieldType.TimestampOffset or MetadataV2FieldType.Time
            ? fieldType
            : null;

    private string? TranslateExactPropertyOrNull(PropertyReference property, FilterTranslationContext context)
        => GetExactTemporalFieldType(property, context) is not null
            ? TranslateExactPropertySql(property, context)
            : null;

    private string TranslateExactPropertySql(PropertyReference property, FilterTranslationContext context)
    {
        var field = context.TryGetField(property.PropertyName)!.Value;
        var text = $"NULLIF({QuoteIdentifier(_attributesColumn)} ->> '{EscapeSqlLiteral(field.Name)}', '')";
        return field.Type == MetadataV2FieldType.Time
            ? ExactTemporalSql.Time(text)
            : ExactTemporalSql.Timestamp(text);
    }

    private bool RequiresExactTemporal(FilterExpression expression, FilterTranslationContext context)
        => _useJsonAttributes && expression is PropertyReference property
            && context.TryGetField(property.PropertyName)?.Type == MetadataV2FieldType.TimestampOffset;

    private enum ComparisonTemporalKind
    {
        None,
        Date,
        Timestamp,
        Time,
        Interval
    }

    private static bool IsInterval(FilterExpression expression, FilterTranslationContext context)
        => ClassifyTemporal(expression, context) == ComparisonTemporalKind.Interval;

    private static ComparisonTemporalKind ClassifyTemporal(FilterExpression expression, FilterTranslationContext context)
        => expression switch
        {
            PropertyReference property => ClassifyField(context.TryGetField(property.PropertyName)?.Type),
            Literal literal => ClassifyLiteral(literal),
            FunctionCall function => ClassifyFunction(function, context),
            BinaryExpression { Operator: BinaryOperator.Add } add =>
                ClassifySum(ClassifyTemporal(add.Left, context), ClassifyTemporal(add.Right, context)),
            BinaryExpression { Operator: BinaryOperator.Subtract } subtract =>
                ClassifyDifference(ClassifyTemporal(subtract.Left, context), ClassifyTemporal(subtract.Right, context)),
            _ => ComparisonTemporalKind.None
        };

    private static ComparisonTemporalKind ClassifyField(MetadataV2FieldType? type)
        => type switch
        {
            MetadataV2FieldType.Date => ComparisonTemporalKind.Date,
            MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset => ComparisonTemporalKind.Timestamp,
            MetadataV2FieldType.Time => ComparisonTemporalKind.Time,
            _ => ComparisonTemporalKind.None
        };

    private static ComparisonTemporalKind ClassifyLiteral(Literal literal)
        => literal switch
        {
            { Value: null } => ComparisonTemporalKind.None,
            { Value: TimeOnly } => ComparisonTemporalKind.Time,
            { Type: LiteralType.Date } or { Value: DateOnly } => ComparisonTemporalKind.Date,
            { Type: LiteralType.DateTime } or { Value: DateTimeOffset or DateTime } => ComparisonTemporalKind.Timestamp,
            _ => ComparisonTemporalKind.None
        };

    private static ComparisonTemporalKind ClassifyFunction(FunctionCall function, FilterTranslationContext context)
        => function.FunctionName.ToUpperInvariant() switch
        {
            "NOW" or "CURRENT_TIMESTAMP" or "MINDATETIME" or "MAXDATETIME" => ComparisonTemporalKind.Timestamp,
            "CURRENT_DATE" or "DATE" => ComparisonTemporalKind.Date,
            "CURRENT_TIME" or "TIME" => ComparisonTemporalKind.Time,
            "INTERVAL" => ComparisonTemporalKind.Interval,
            "CAST" => ClassifyCast(function),
            "COALESCE" => ClassifyResults(function.Arguments, context),
            "NULLIF" => ClassifyResults(function.Arguments.Take(1), context),
            "IIF" => ClassifyResults(function.Arguments.Skip(1), context),
            "CASE" => ClassifyResults(CaseResults(function.Arguments), context),
            _ => ComparisonTemporalKind.None
        };

    private static ComparisonTemporalKind ClassifyCast(FunctionCall function)
        => function.Arguments.Count == 2
            && function.Arguments[1] is Literal { Type: LiteralType.Text, Value: string targetType }
            ? SplitCastType(targetType.Trim('\'', '"').ToUpperInvariant()).BaseType switch
            {
                "DATE" => ComparisonTemporalKind.Date,
                "TIMESTAMP" => ComparisonTemporalKind.Timestamp,
                "TIME" => ComparisonTemporalKind.Time,
                _ => ComparisonTemporalKind.None
            }
            : ComparisonTemporalKind.None;

    private static IEnumerable<FilterExpression> CaseResults(IReadOnlyList<FilterExpression> arguments)
        => arguments.Where((_, index) => index % 2 == 1 || (index == arguments.Count - 1 && arguments.Count % 2 == 1));

    // PostgreSQL widens a mix of dates and timestamps to a timestamp.
    private static ComparisonTemporalKind ClassifyResults(IEnumerable<FilterExpression> results, FilterTranslationContext context)
    {
        var kinds = results
            .Where(static result => result is not Literal { Value: null })
            .Select(result => ClassifyTemporal(result, context))
            .Distinct()
            .ToArray();
        return kinds switch
        {
            [var only] => only,
            [ComparisonTemporalKind.Date, ComparisonTemporalKind.Timestamp] or [ComparisonTemporalKind.Timestamp, ComparisonTemporalKind.Date] => ComparisonTemporalKind.Timestamp,
            _ => ComparisonTemporalKind.None
        };
    }

    private static ComparisonTemporalKind ClassifySum(ComparisonTemporalKind left, ComparisonTemporalKind right)
        => right == ComparisonTemporalKind.Interval
            ? ShiftByInterval(left)
            : left == ComparisonTemporalKind.Interval ? ShiftByInterval(right) : ComparisonTemporalKind.None;

    // Two dates differ by an integer number of days, not by an interval.
    private static ComparisonTemporalKind ClassifyDifference(ComparisonTemporalKind left, ComparisonTemporalKind right)
        => (left, right) switch
        {
            (_, ComparisonTemporalKind.Interval) => ShiftByInterval(left),
            (ComparisonTemporalKind.Date, ComparisonTemporalKind.Date) => ComparisonTemporalKind.None,
            (ComparisonTemporalKind.Date or ComparisonTemporalKind.Timestamp, ComparisonTemporalKind.Date or ComparisonTemporalKind.Timestamp) => ComparisonTemporalKind.Interval,
            (ComparisonTemporalKind.Time, ComparisonTemporalKind.Time) => ComparisonTemporalKind.Interval,
            _ => ComparisonTemporalKind.None
        };

    private static ComparisonTemporalKind ShiftByInterval(ComparisonTemporalKind kind)
        => kind == ComparisonTemporalKind.Date ? ComparisonTemporalKind.Timestamp : kind;

    private static bool IsCompatibleSubtractOperand(
        MetadataV2FieldType exactType,
        FilterExpression operand,
        FilterTranslationContext context)
    {
        var kind = ClassifyTemporal(operand, context);
        return exactType == MetadataV2FieldType.Time
            ? kind == ComparisonTemporalKind.Time
            : kind is ComparisonTemporalKind.Date or ComparisonTemporalKind.Timestamp;
    }
}

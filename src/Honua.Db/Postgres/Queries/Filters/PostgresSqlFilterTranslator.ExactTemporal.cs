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
            var validAdd = (types.Left is not null && types.Right is null && IsIntervalExpression(binary.Right, context))
                || (types.Right is not null && types.Left is null && IsIntervalExpression(binary.Left, context));
            if (!validAdd)
            {
                throw new ArgumentException("Exact temporal addition requires an INTERVAL operand.");
            }
            return;
        }

        if (binary.Operator == BinaryOperator.Subtract)
        {
            var validSub = (types.Left is { } lt && (IsIntervalExpression(binary.Right, context) || IsCompatibleSubtractOperand(lt, binary.Right, context)))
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
        if (IsTimestampOrDateExpression(operand, context))
        {
            throw new ArgumentException("Time-only fields cannot be compared with date or timestamp expressions.");
        }

        if (operand is Literal { Value: not null } literal)
        {
            return TranslateExactLiteral(MetadataV2FieldType.Time, literal);
        }

        return IsTimeOnlyExpression(operand, context)
            ? $"EXTRACT(EPOCH FROM ({TranslateExpression(operand, context)})::time)"
            : TranslateExpression(operand, context);
    }

    private string TranslateOppositeTimestampOffsetOperand(FilterExpression operand, FilterTranslationContext context)
    {
        if (IsTimeOnlyExpression(operand, context))
        {
            throw new ArgumentException("Time-only fields cannot be compared with date or timestamp expressions.");
        }

        if (operand is Literal { Value: not null } literal)
        {
            return TranslateExactLiteral(MetadataV2FieldType.TimestampOffset, literal);
        }

        return IsTimestampOrDateExpression(operand, context)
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

    private static bool IsTimestampOrDateExpression(FilterExpression expression, FilterTranslationContext context)
        => expression switch
        {
            PropertyReference property => context.TryGetField(property.PropertyName)?.Type is
                MetadataV2FieldType.DateTime or MetadataV2FieldType.Date or MetadataV2FieldType.TimestampOffset,
            Literal { Type: LiteralType.Date or LiteralType.DateTime, Value: not null } => true,
            Literal { Value: DateTimeOffset or DateTime or DateOnly } => true,
            FunctionCall function => function.FunctionName.ToUpperInvariant() is
                "NOW" or "CURRENT_TIMESTAMP" or "CURRENT_DATE" or "DATE" or "MINDATETIME" or "MAXDATETIME"
                || GetCastBaseType(function) is "DATE" or "TIMESTAMP",
            BinaryExpression { Operator: BinaryOperator.Add } add =>
                (IsTimestampOrDateExpression(add.Left, context) && IsIntervalExpression(add.Right, context))
                || (IsIntervalExpression(add.Left, context) && IsTimestampOrDateExpression(add.Right, context)),
            BinaryExpression { Operator: BinaryOperator.Subtract } sub =>
                IsTimestampOrDateExpression(sub.Left, context) && IsIntervalExpression(sub.Right, context),
            _ => false
        };

    private static bool IsTimeOnlyExpression(FilterExpression expression, FilterTranslationContext context)
        => expression switch
        {
            PropertyReference property => context.TryGetField(property.PropertyName)?.Type == MetadataV2FieldType.Time,
            Literal { Value: TimeOnly } => true,
            FunctionCall function => function.FunctionName.ToUpperInvariant() is "CURRENT_TIME" or "TIME"
                || GetCastBaseType(function) == "TIME",
            BinaryExpression { Operator: BinaryOperator.Add } add =>
                (IsTimeOnlyExpression(add.Left, context) && IsIntervalExpression(add.Right, context))
                || (IsIntervalExpression(add.Left, context) && IsTimeOnlyExpression(add.Right, context)),
            BinaryExpression { Operator: BinaryOperator.Subtract } sub =>
                IsTimeOnlyExpression(sub.Left, context) && IsIntervalExpression(sub.Right, context),
            _ => false
        };

    private static bool IsDateOnlyExpression(FilterExpression expression, FilterTranslationContext context)
        => expression switch
        {
            PropertyReference property => context.TryGetField(property.PropertyName)?.Type == MetadataV2FieldType.Date,
            Literal { Type: LiteralType.Date, Value: not null } or Literal { Value: DateOnly } => true,
            FunctionCall function => function.FunctionName.ToUpperInvariant() is "CURRENT_DATE" or "DATE"
                || GetCastBaseType(function) == "DATE",
            _ => false
        };

    private static bool IsIntervalExpression(FilterExpression expression, FilterTranslationContext context)
        => expression switch
        {
            FunctionCall function => string.Equals(function.FunctionName, "INTERVAL", StringComparison.OrdinalIgnoreCase),
            BinaryExpression { Operator: BinaryOperator.Subtract } sub =>
                (IsTimestampOrDateExpression(sub.Left, context)
                    && IsTimestampOrDateExpression(sub.Right, context)
                    && !(IsDateOnlyExpression(sub.Left, context) && IsDateOnlyExpression(sub.Right, context)))
                || (IsTimeOnlyExpression(sub.Left, context) && IsTimeOnlyExpression(sub.Right, context)),
            _ => false
        };

    private static string? GetCastBaseType(FunctionCall function)
        => string.Equals(function.FunctionName, "CAST", StringComparison.OrdinalIgnoreCase)
            && function.Arguments.Count == 2
            && function.Arguments[1] is Literal { Type: LiteralType.Text, Value: string raw }
            ? SplitCastType(raw.Trim('\'', '"').ToUpperInvariant()).BaseType
            : null;

    private static bool IsCompatibleSubtractOperand(
        MetadataV2FieldType exactType,
        FilterExpression operand,
        FilterTranslationContext context)
        => exactType == MetadataV2FieldType.Time
            ? IsTimeOnlyExpression(operand, context)
            : IsTimestampOrDateExpression(operand, context);
}

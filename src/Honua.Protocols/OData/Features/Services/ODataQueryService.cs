// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed partial class ODataQueryService
{
    private readonly IFilterExpressionService _filterExpressionService;
    private readonly IQueryParameterAdapter<ODataQueryParameters> _queryParameterAdapter;
    private readonly IQueryProcessor _queryProcessor;

    public ODataQueryService(
        IFilterExpressionService filterExpressionService,
        IQueryParameterAdapter<ODataQueryParameters> queryParameterAdapter,
        IQueryProcessor queryProcessor)
    {
        _filterExpressionService = filterExpressionService ?? throw new ArgumentNullException(nameof(filterExpressionService));
        _queryParameterAdapter = queryParameterAdapter ?? throw new ArgumentNullException(nameof(queryParameterAdapter));
        _queryProcessor = queryProcessor ?? throw new ArgumentNullException(nameof(queryProcessor));
    }

    public async Task<(FeatureQuery Query, string? Error)> BuildFeatureQueryAsync(
        string? filter,
        string? orderby,
        int? resultRecordCount,
        int? resultOffset,
        MetadataV2Object resource,
        string? select = null,
        string? expand = null,
        bool? count = null,
        string? compute = null,
        string? format = null,
        BoundingBox? bbox = null,
        int? publicLayerId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var conversion = await _queryParameterAdapter.ConvertAsync(
            new ODataQueryParameters
            {
                Filter = filter,
                OrderBy = orderby,
                Top = resultRecordCount,
                Skip = resultOffset,
                Select = select,
                Expand = expand,
                Count = count,
                Compute = compute,
                Format = format
            },
            resource,
            cancellationToken).ConfigureAwait(false);

        if (!conversion.IsSuccess || conversion.Query == null)
        {
            return (new FeatureQuery(), conversion.ErrorMessage ?? "Invalid OData query.");
        }

        var unifiedQuery = conversion.Query.Value;
        if (publicLayerId.HasValue && unifiedQuery.Filter is { Expression: { } expression } queryFilter)
        {
            unifiedQuery = unifiedQuery with
            {
                Filter = queryFilter with { Expression = BindPublicLayerId(expression, publicLayerId.Value) }
            };
        }
        var visibleResource = resource.WithoutHiddenSchemaFields();
        var validation = _queryProcessor.ValidateQuery(unifiedQuery, visibleResource);
        if (!validation.IsValid)
        {
            return (new FeatureQuery(), validation.ErrorMessage ?? "Invalid OData query.");
        }

        var optimized = _queryProcessor.OptimizeQuery(unifiedQuery, visibleResource);
        var featureQuery = _queryProcessor.ToFeatureQuery(optimized, visibleResource);
        if (ODataKeysetPaging.AppliesToDefaultOrder(orderby))
        {
            // Order by the storage key that ObjectId shows. By name, a published objectid field would win.
            featureQuery = featureQuery with { OrderBy = null };
        }

        // bbox shorthand: attach an envelope spatial filter through the shared spatial-filter
        // helper so the canonical query pipeline applies viewport windowing instead of the
        // OData adapter requiring a verbose geo.intersects(...) WKT polygon for the common case.
        // This is a display/windowing path (envelope-only semantics) per the bbox spatial rule.
        if (bbox is { } box)
        {
            var spatialFilter = SpatialFilterHelpers.CreateBboxSpatialFilter(
                box.MinX,
                box.MinY,
                box.MaxX,
                box.MaxY,
                box.SpatialReferenceId ?? resource.ReadSrid() ?? 4326);
            featureQuery = featureQuery with { SpatialFilter = spatialFilter };
        }

        return (featureQuery, null);
    }

    public IEnumerable<Dictionary<string, object?>> ApplyBasicFilter(
        IEnumerable<Dictionary<string, object?>> layerPayloads,
        string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return layerPayloads;
        }

        var parseResult = _filterExpressionService.Parse(FilterLanguage.OData, filter);
        if (!parseResult.IsSuccess)
        {
            throw new ArgumentException(parseResult.ErrorMessage ?? "Invalid OData filter.");
        }

        if (parseResult.Expression == null)
        {
            return layerPayloads;
        }

        return layerPayloads.Where(payload => EvaluateLayerPayloadFilter(parseResult.Expression, payload));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Kept as an instance method to preserve the current service API shape.")]
    public object[] ApplyFieldSelection(Dictionary<string, object?>[] data, string select)
    {
        var fields = select.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (fields.Contains("*"))
        {
            return data.Cast<object>().ToArray();
        }

        return data.Select(item =>
        {
            var dict = new Dictionary<string, object?>();

            if (item is IDictionary<string, object?> existingDict)
            {
                // If it's already a dictionary, filter based on selected fields
                foreach (var kvp in existingDict)
                {
                    var isExpandedNavigation = kvp.Value is object?[] || kvp.Value is Dictionary<string, object?>;
                    if (kvp.Key.StartsWith("@odata.", StringComparison.OrdinalIgnoreCase) ||
                        ODataUtilityService.IsKeyProperty(kvp.Key) ||
                        isExpandedNavigation ||
                        fields.Contains(kvp.Key) ||
                        ODataDynamicPropertyTypes.IsAnnotationOf(kvp.Key, fields))
                    {
                        dict[kvp.Key] = kvp.Value;
                    }
                }
            }

            return dict;
        }).ToArray();
    }

    public SqlFragment? ConvertODataFilterToSqlFragment(string? odataFilter, MetadataV2Object resource, int? publicLayerId = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (string.IsNullOrWhiteSpace(odataFilter))
        {
            return null;
        }

        var visibleResource = resource.WithoutHiddenSchemaFields();
        var parseResult = _filterExpressionService.ParseAndNormalize(FilterLanguage.OData, odataFilter, visibleResource);
        if (!parseResult.IsSuccess)
        {
            throw new ArgumentException(parseResult.ErrorMessage ?? "Invalid OData filter.");
        }

        if (parseResult.Expression is null)
        {
            return null;
        }

        var expression = publicLayerId.HasValue
            ? BindPublicLayerId(parseResult.Expression, publicLayerId.Value)
            : parseResult.Expression;
        var translationResult = _filterExpressionService.Translate(expression, visibleResource);
        if (!translationResult.IsSuccess)
        {
            throw new ArgumentException(translationResult.ErrorMessage ?? "Invalid OData filter.");
        }

        return translationResult.SqlFilter;
    }


    private static FilterExpression BindPublicLayerId(FilterExpression expression, int publicLayerId)
        => FilterExpressionHelpers.RewriteProperties(expression, property =>
            property.PropertyName.Equals("LayerId", StringComparison.OrdinalIgnoreCase)
                ? new Literal(publicLayerId, LiteralType.Number)
                : property);

    private static bool EvaluateLayerPayloadFilter(
        FilterExpression expression,
        IReadOnlyDictionary<string, object?> payload)
    {
        var result = EvaluateExpression(expression, payload);
        if (result is bool booleanResult)
        {
            return booleanResult;
        }

        if (result is null)
        {
            return false;
        }

        throw new ArgumentException("OData filter did not evaluate to a boolean expression.");
    }

    private static object? EvaluateExpression(
        FilterExpression expression,
        IReadOnlyDictionary<string, object?> payload)
    {
        return expression switch
        {
            BinaryExpression binary => EvaluateBinary(binary, payload),
            UnaryExpression unary => EvaluateUnary(unary, payload),
            PropertyReference property => GetLayerPayloadPropertyValue(payload, property.PropertyName),
            Literal literal => literal.Value,
            FunctionCall function => EvaluateFunction(function, payload),
            _ => throw new ArgumentException($"Unsupported OData filter expression: {expression.GetType().Name}")
        };
    }

    private static object? EvaluateBinary(
        BinaryExpression expression,
        IReadOnlyDictionary<string, object?> payload)
    {
        if (expression.Operator is BinaryOperator.And or BinaryOperator.Or)
        {
            return EvaluateLogical(expression, payload);
        }

        if (expression.Operator is BinaryOperator.Add or BinaryOperator.Subtract or BinaryOperator.Multiply or BinaryOperator.Divide or BinaryOperator.Div or BinaryOperator.Modulo)
        {
            return EvaluateArithmetic(expression, payload);
        }

        if (expression.Operator is BinaryOperator.In or BinaryOperator.NotIn)
        {
            var matched = EvaluateIn(expression, payload);
            return expression.Operator == BinaryOperator.In ? matched : !matched;
        }

        var left = EvaluateExpression(expression.Left, payload);
        var right = EvaluateExpression(expression.Right, payload);

        if ((left is null || right is null) &&
            (IsPositionOrSubstring(expression.Left) || IsPositionOrSubstring(expression.Right) || IsOrderedComparison(expression.Operator)))
        {
            return null;
        }

        return expression.Operator switch
        {
            BinaryOperator.Equal => AreEqual(left, right),
            BinaryOperator.NotEqual => !AreEqual(left, right),
            BinaryOperator.GreaterThan => Compare(left, right) > 0,
            BinaryOperator.GreaterThanOrEqual => Compare(left, right) >= 0,
            BinaryOperator.LessThan => Compare(left, right) < 0,
            BinaryOperator.LessThanOrEqual => Compare(left, right) <= 0,
            _ => throw new ArgumentException($"Unsupported binary operator {expression.Operator}.")
        };
    }

    private static bool IsPositionOrSubstring(FilterExpression expression)
        => expression is FunctionCall { FunctionName: "POSITION" or "SUBSTRING" };

    private static bool IsOrderedComparison(BinaryOperator op)
        => op is BinaryOperator.GreaterThan or BinaryOperator.GreaterThanOrEqual
            or BinaryOperator.LessThan or BinaryOperator.LessThanOrEqual;

    private static double? EvaluateArithmetic(
        BinaryExpression expression,
        IReadOnlyDictionary<string, object?> payload)
    {
        var leftRaw = EvaluateExpression(expression.Left, payload);
        var rightRaw = EvaluateExpression(expression.Right, payload);
        if (leftRaw is null || rightRaw is null)
        {
            return null;
        }

        var leftNumber = ToNumber(leftRaw);
        var rightNumber = ToNumber(rightRaw);

        return expression.Operator switch
        {
            BinaryOperator.Add => leftNumber + rightNumber,
            BinaryOperator.Subtract => leftNumber - rightNumber,
            BinaryOperator.Multiply => leftNumber * rightNumber,
            BinaryOperator.Divide => NumericTolerance.IsEffectivelyZero(rightNumber) ? throw new ArgumentException("Division by zero.") : leftNumber / rightNumber,
            BinaryOperator.Div => NumericTolerance.IsEffectivelyZero(rightNumber) ? throw new ArgumentException("Division by zero.") : Math.Truncate(leftNumber / rightNumber),
            BinaryOperator.Modulo => NumericTolerance.IsEffectivelyZero(rightNumber) ? throw new ArgumentException("Modulo by zero.") : leftNumber % rightNumber,
            _ => throw new ArgumentException($"Unsupported arithmetic operator {expression.Operator}.")
        };
    }

    private static bool EvaluateIn(
        BinaryExpression expression,
        IReadOnlyDictionary<string, object?> payload)
    {
        var candidate = EvaluateExpression(expression.Left, payload);
        if (expression.Right is not ValueList list)
        {
            throw new ArgumentException("IN operator requires a value list.");
        }

        return list.Values.Any(item => AreEqual(candidate, EvaluateExpression(item, payload)));
    }

    private static bool? EvaluateLogical(
        BinaryExpression expression,
        IReadOnlyDictionary<string, object?> payload)
    {
        var left = ToNullableBoolean(EvaluateExpression(expression.Left, payload));
        var right = ToNullableBoolean(EvaluateExpression(expression.Right, payload));
        if (expression.Operator == BinaryOperator.And)
        {
            return left == false || right == false ? false : left == true && right == true ? true : null;
        }

        return left == true || right == true ? true : left == false && right == false ? false : null;
    }

    private static bool? ToNullableBoolean(object? value)
        => value is null ? null : ToBoolean(value);

    private static bool? EvaluateUnary(UnaryExpression expression, IReadOnlyDictionary<string, object?> payload)
    {
        var operand = EvaluateExpression(expression.Operand, payload);
        return expression.Operator switch
        {
            UnaryOperator.Not => operand is null ? null : !ToBoolean(operand),
            UnaryOperator.IsNull => operand == null,
            UnaryOperator.IsNotNull => operand != null,
            _ => throw new ArgumentException($"Unsupported unary operator {expression.Operator}.")
        };
    }

    private static object? EvaluateFunction(FunctionCall function, IReadOnlyDictionary<string, object?> payload)
    {
        var name = function.FunctionName.ToUpperInvariant();
        var args = function.Arguments.Select(arg => EvaluateExpression(arg, payload)).ToArray();

        return name switch
        {
            "POSITION" => EvaluatePosition(args),
            "LOWER" => args.Length == 1 ? (args[0] is null ? null : Convert.ToString(args[0], CultureInfo.InvariantCulture)?.ToLowerInvariant()) : throw new ArgumentException("LOWER requires one argument."),
            "UPPER" => args.Length == 1 ? (args[0] is null ? null : Convert.ToString(args[0], CultureInfo.InvariantCulture)?.ToUpperInvariant()) : throw new ArgumentException("UPPER requires one argument."),
            "TRIM" => args.Length == 1 ? (args[0] is null ? null : Convert.ToString(args[0], CultureInfo.InvariantCulture)?.Trim()) : throw new ArgumentException("TRIM requires one argument."),
            "LENGTH" => args.Length == 1 ? (args[0] is null ? null : Convert.ToString(args[0], CultureInfo.InvariantCulture)?.Length) : throw new ArgumentException("LENGTH requires one argument."),
            "SUBSTRING" => EvaluateSubstring(args),
            "REPLACE" => EvaluateReplace(args),
            "CONCAT" => EvaluateConcat(args),
            "NOW" => args.Length == 0 ? DateTimeOffset.UtcNow : throw new ArgumentException("NOW does not accept arguments."),
            _ => throw new ArgumentException($"Unsupported function '{function.FunctionName}'.")
        };
    }

    private static string? EvaluateReplace(object?[] args)
    {
        if (args.Length != 3)
        {
            throw new ArgumentException("REPLACE requires three arguments.");
        }

        if (args[0] is null)
        {
            return null;
        }

        var source = Convert.ToString(args[0], CultureInfo.InvariantCulture);
        if (source is null)
        {
            return null;
        }

        var oldValue = Convert.ToString(args[1], CultureInfo.InvariantCulture) ?? string.Empty;
        var newValue = Convert.ToString(args[2], CultureInfo.InvariantCulture) ?? string.Empty;
        EnsureReplaceOutputWithinLimit(source, oldValue, newValue);
        return oldValue.Length == 0
            ? source
            : source.Replace(oldValue, newValue, StringComparison.Ordinal);
    }

    private static void EnsureReplaceOutputWithinLimit(string source, string oldValue, string newValue)
    {
        var maxLength = FilterStringAmplificationGuard.MaxDerivedStringLength;
        if (source.Length > maxLength)
        {
            throw new ArgumentException($"Derived string exceeds the maximum length of {maxLength} characters.");
        }

        if (oldValue.Length == 0 || newValue.Length <= oldValue.Length)
        {
            return;
        }

        var growthPerMatch = newValue.Length - oldValue.Length;
        long projected = source.Length;
        var searchIndex = 0;
        while ((searchIndex = source.IndexOf(oldValue, searchIndex, StringComparison.Ordinal)) >= 0)
        {
            projected += growthPerMatch;
            if (projected > maxLength)
            {
                throw new ArgumentException($"Derived string exceeds the maximum length of {maxLength} characters.");
            }

            searchIndex += oldValue.Length;
        }
    }

    private static string? EvaluateConcat(object?[] args)
    {
        var maxLength = FilterStringAmplificationGuard.MaxDerivedStringLength;
        var parts = new string[args.Length];
        long totalLength = 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is null)
            {
                return null;
            }

            var part = Convert.ToString(args[i], CultureInfo.InvariantCulture) ?? string.Empty;
            totalLength += part.Length;
            if (totalLength > maxLength)
            {
                throw new ArgumentException($"Derived string exceeds the maximum length of {maxLength} characters.");
            }

            parts[i] = part;
        }

        return string.Concat(parts);
    }

    private static int? EvaluatePosition(object?[] args)
    {
        if (args.Length != 2)
        {
            throw new ArgumentException("POSITION requires two arguments.");
        }

        if (args[0] is null || args[1] is null)
        {
            return null;
        }

        var needle = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty;
        var haystack = Convert.ToString(args[1], CultureInfo.InvariantCulture) ?? string.Empty;
        var index = haystack.IndexOf(needle, StringComparison.Ordinal);
        return index < 0 ? 0 : index + 1;
    }

    private static string? EvaluateSubstring(object?[] args)
    {
        if (args.Length is < 2 or > 3)
        {
            throw new ArgumentException("SUBSTRING requires 2 or 3 arguments.");
        }

        if (args[0] is null || args[1] is null || (args.Length == 3 && args[2] is null))
        {
            return null;
        }

        var value = Convert.ToString(args[0], CultureInfo.InvariantCulture) ?? string.Empty;
        var startIndex = RequireFiniteNumber(args[1], "SUBSTRING start") - 1d;
        var start = ClampIndex(startIndex, value.Length);
        if (args.Length == 2)
        {
            return start >= value.Length ? string.Empty : value[start..];
        }

        var requestedLength = RequireFiniteNumber(args[2], "SUBSTRING length");
        if (requestedLength <= 0d || start >= value.Length)
        {
            return string.Empty;
        }

        var maxLength = ClampIndex(requestedLength, value.Length - start);
        return value.Substring(start, maxLength);
    }

    private static double RequireFiniteNumber(object? value, string argumentName)
    {
        var number = ToNumber(value);
        return double.IsFinite(number)
            ? number
            : throw new ArgumentException($"{argumentName} must be a finite number.");
    }

    private static int ClampIndex(double value, int upperBound)
    {
        if (value <= 0d)
        {
            return 0;
        }

        return value >= upperBound ? upperBound : (int)value;
    }

    private static object? GetLayerPayloadPropertyValue(
        IReadOnlyDictionary<string, object?> payload,
        string propertyName)
    {
        if (payload.TryGetValue(propertyName, out var value))
        {
            return value;
        }

        throw new ArgumentException($"Unknown layer property '{propertyName}'.");
    }

    private static bool AreEqual(object? left, object? right)
    {
        if (left == null && right == null)
        {
            return true;
        }

        if (left == null || right == null)
        {
            return false;
        }

        if (left is string leftString && right is string rightString)
        {
            // OData v4.01 §5.1.1.1.1: Edm.String eq is exact (case-sensitive) match.
            return string.Equals(leftString, rightString, StringComparison.Ordinal);
        }

        if (TryCompareDecimalText(left, right) is { } decimalComparison)
        {
            return decimalComparison == 0;
        }

        if (IsNumber(left) && IsNumber(right))
        {
            return AreNumbersEqual(left, right);
        }

        if (TryGetDateTimeOffset(left, out var leftDate) && TryGetDateTimeOffset(right, out var rightDate))
        {
            return leftDate.Equals(rightDate);
        }

        return left.Equals(right);
    }

    private static int Compare(object? left, object? right)
    {
        if (left == null || right == null)
        {
            throw new ArgumentException("Cannot compare null values.");
        }

        if (TryCompareDecimalText(left, right) is { } decimalComparison)
        {
            return decimalComparison;
        }

        if (IsNumber(left) && IsNumber(right))
        {
            return CompareNumbers(left, right);
        }

        if (TryGetDateTimeOffset(left, out var leftDate) && TryGetDateTimeOffset(right, out var rightDate))
        {
            return leftDate.CompareTo(rightDate);
        }

        if (left is string leftString && right is string rightString)
        {
            // OData v4.01 §13 conformance: operators on Edm.String are case-sensitive.
            return string.Compare(leftString, rightString, StringComparison.Ordinal);
        }

        throw new ArgumentException("Unsupported comparison types in OData filter.");
    }

    private static bool ToBoolean(object? value)
    {
        if (value is bool boolValue)
        {
            return boolValue;
        }

        throw new ArgumentException("Expected boolean value in OData filter.");
    }

    private static double ToNumber(object? value)
    {
        if (value == null)
        {
            throw new ArgumentException("Expected numeric value in OData filter.");
        }

        return value switch
        {
            int i => i,
            long l => l,
            float f => f,
            double d => d,
            decimal m => (double)m,
            ODataDecimalText dt when double.TryParse(dt.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDecimal) => parsedDecimal,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => throw new ArgumentException($"Unsupported numeric value '{value}'.")
        };
    }

    private static bool IsNumber(object value)
        => value is int or long or float or double or decimal or ODataDecimalText;

    private static int? TryCompareDecimalText(object left, object right)
    {
        if (left is not ODataDecimalText && right is not ODataDecimalText)
        {
            return null;
        }

        return ToDecimalText(left) is { } leftDecimal && ToDecimalText(right) is { } rightDecimal
            ? leftDecimal.CompareTo(rightDecimal)
            : null;
    }

    private static ODataDecimalText? ToDecimalText(object value) => value switch
    {
        ODataDecimalText exact => exact,
        string text => ODataDecimalText.Parse(text),
        _ => FormatExactNumber(value) is { } formatted ? ODataDecimalText.Parse(formatted) : null
    };

    private static string? FormatExactNumber(object value) => value switch
    {
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        double d when double.IsFinite(d) && decimal.TryParse(d.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var dec)
            => dec.ToString(CultureInfo.InvariantCulture),
        float f when float.IsFinite(f) && decimal.TryParse(f.ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var dec)
            => dec.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static bool AreNumbersEqual(object left, object right)
    {
        if (left is int or long && right is int or long)
        {
            return Convert.ToInt64(left, CultureInfo.InvariantCulture) == Convert.ToInt64(right, CultureInfo.InvariantCulture);
        }

        if (left is int or long or decimal && right is int or long or decimal)
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture) == Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        }

        return NumericTolerance.NearlyEqual(ToNumber(left), ToNumber(right));
    }

    private static int CompareNumbers(object left, object right)
    {
        if (left is int or long && right is int or long)
        {
            return Convert.ToInt64(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToInt64(right, CultureInfo.InvariantCulture));
        }

        if (left is int or long or decimal && right is int or long or decimal)
        {
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture).CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
        }

        return ToNumber(left).CompareTo(ToNumber(right));
    }

    private static bool TryGetDateTimeOffset(object value, out DateTimeOffset dateTimeOffset)
    {
        dateTimeOffset = default;

        if (value is DateTimeOffset dto)
        {
            dateTimeOffset = dto;
            return true;
        }

        if (value is DateTime dateTime)
        {
            dateTimeOffset = new DateTimeOffset(dateTime);
            return true;
        }

        if (value is DateOnly dateOnly)
        {
            dateTimeOffset = new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
            return true;
        }

        return false;
    }

}

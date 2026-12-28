// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private static bool TryValidateCalcExpression(string expression, out string? error)
    {
        var parser = new CalcSqlExpressionParser(expression, new Dictionary<string, object?>(), validationOnly: true);
        return parser.TryParse(out _, out error);
    }

    internal static bool TryInspectCalcExpression(
        string expression,
        out IReadOnlyCollection<string> sourceFields,
        out string? error)
    {
        var parser = new CalcSqlExpressionParser(expression, new Dictionary<string, object?>(), validationOnly: true);
        var parsed = parser.TryParse(out _, out error);
        sourceFields = parser.SourceFields;
        return parsed;
    }

    internal static bool TryEvaluateCalcExpression(
        string expression,
        IReadOnlyDictionary<string, object?> attributes,
        out object? value,
        out string? error)
    {
        var parser = new CalcSqlExpressionParser(expression, ToCaseInsensitiveAttributes(attributes));
        return parser.TryParse(out value, out error);
    }

    private static Dictionary<string, object?> ToCaseInsensitiveAttributes(
        IReadOnlyDictionary<string, object?> attributes)
    {
        if (attributes is Dictionary<string, object?> dictionary
            && dictionary.Comparer == StringComparer.OrdinalIgnoreCase)
        {
            return dictionary;
        }

        var copy = new Dictionary<string, object?>(attributes.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in attributes)
        {
            copy[pair.Key] = pair.Value;
        }

        return copy;
    }

    private static bool TryParseCalcExpressionEntries(string calcExpression, out CalcExpressionEntry[] expressions)
    {
        expressions = [];

        try
        {
            using var document = JsonDocument.Parse(calcExpression);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var parsedExpressions = new List<CalcExpressionEntry>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                string? field = null;
                if (element.TryGetProperty("field", out var fieldElement) &&
                    fieldElement.ValueKind != JsonValueKind.Null)
                {
                    if (fieldElement.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    field = fieldElement.GetString();
                }

                string? sqlExpression = null;
                if (element.TryGetProperty("sqlExpression", out var sqlExpressionElement) &&
                    sqlExpressionElement.ValueKind != JsonValueKind.Null)
                {
                    if (sqlExpressionElement.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    sqlExpression = sqlExpressionElement.GetString();
                }

                if (sqlExpression is null && element.TryGetProperty("expression", out var expressionElement) &&
                    expressionElement.ValueKind != JsonValueKind.Null)
                {
                    if (expressionElement.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    sqlExpression = expressionElement.GetString();
                }

                var hasValue = element.TryGetProperty("value", out var valueElement) &&
                               valueElement.ValueKind != JsonValueKind.Undefined;
                object? value = null;
                if (hasValue && !TryReadCalcValue(valueElement, out value))
                {
                    return false;
                }

                parsedExpressions.Add(new CalcExpressionEntry
                {
                    Field = field,
                    SqlExpression = sqlExpression,
                    HasValue = hasValue,
                    Value = value
                });
            }

            expressions = [.. parsedExpressions];
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed class CalcExpressionEntry
    {
        [System.Text.Json.Serialization.JsonPropertyName("field")]
        public string? Field { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("sqlExpression")]
        public string? SqlExpression { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("value")]
        public object? Value { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasValue { get; set; }
    }

    private static bool TryReadCalcValue(JsonElement element, out object? value)
    {
        value = null;
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.String:
                value = element.GetString();
                return true;
            case JsonValueKind.True:
            case JsonValueKind.False:
                value = element.GetBoolean();
                return true;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var integer))
                {
                    value = integer;
                    return true;
                }

                if (element.TryGetDouble(out var number))
                {
                    value = number;
                    return true;
                }

                return false;
            default:
                return false;
        }
    }
}

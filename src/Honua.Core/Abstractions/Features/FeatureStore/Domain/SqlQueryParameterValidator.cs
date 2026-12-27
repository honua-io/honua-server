// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Domain;

public sealed record OgcSqlParameterExtractionRequest(
    IReadOnlyDictionary<string, string?> QueryValues,
    MetadataV2SqlQueryBinding Binding,
    IReadOnlySet<string>? ExcludedBareNames = null);

public static class SqlQueryParameterValidator
{
    public const int MaxRawViewParamsLength = 4096;
    public const string OgcParameterPrefix = "sqlParam.";

    public static SqlQueryParameterValues ParseViewParams(string? rawViewParams)
    {
        if (string.IsNullOrWhiteSpace(rawViewParams))
        {
            return SqlQueryParameterValues.Empty;
        }

        if (rawViewParams.Length > MaxRawViewParamsLength)
        {
            throw InvalidParam($"viewparams cannot exceed {MaxRawViewParamsLength} characters.");
        }

        var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cursor = 0;
        while (cursor < rawViewParams.Length)
        {
            var (key, value, nextCursor) = ReadViewParamPair(rawViewParams, cursor);
            if (!parsed.TryAdd(key, value))
            {
                throw InvalidParam($"Duplicate viewparams key '{key}'.", key);
            }

            if (parsed.Count > MetadataV2SqlQueryBinding.MaxParameterCount)
            {
                throw InvalidParam($"viewparams cannot specify more than {MetadataV2SqlQueryBinding.MaxParameterCount} parameters.");
            }

            cursor = nextCursor;
        }

        return SqlQueryParameterValues.FromDictionary(parsed);
    }

    public static SqlQueryParameterValues ExtractOgcParameters(OgcSqlParameterExtractionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var declared = request.Binding.Parameters
            .ToDictionary(static p => p.Name, static p => p.Name, StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (TryFindQueryKey(request.QueryValues, "viewparams") is { } rawViewParams)
        {
            foreach (var entry in ParseViewParams(rawViewParams).Entries)
            {
                values[entry.Key] = entry.Value;
            }
        }

        var context = new OgcEntryCollectionContext(values, declared, request.ExcludedBareNames);
        foreach (var entry in request.QueryValues)
        {
            CollectOgcEntry(context, entry);
        }

        return SqlQueryParameterValues.FromDictionary(values);
    }

    public static ResolvedSqlQueryParameters ResolveBoundValues(
        CompiledSqlQuery compiled,
        SqlQueryParameterValues? supplied)
    {
        ArgumentNullException.ThrowIfNull(compiled);

        var suppliedMap = ValidateSuppliedKeys(compiled, supplied);
        var typedValues = new object[compiled.Parameters.Length];
        var canonical = new Dictionary<string, string>(compiled.Parameters.Length, StringComparer.Ordinal);
        for (var i = 0; i < compiled.Parameters.Length; i++)
        {
            var parameter = compiled.Parameters[i];
            var rawValue = ResolveRawValue(parameter, suppliedMap);
            ValidateAgainstPattern(parameter, rawValue);
            typedValues[i] = CoerceValue(parameter, rawValue);
            canonical[parameter.Name] = rawValue;
        }

        var canonicalValues = SqlQueryParameterValues.FromDictionary(canonical);
        return new ResolvedSqlQueryParameters(typedValues, canonicalValues, canonicalValues.ComputeFingerprint());
    }

    internal static string? ValidateDefaultValue(CompiledSqlQueryParameter parameter)
    {
        if (parameter.DefaultValue is null)
        {
            return null;
        }

        try
        {
            ValidateAgainstPattern(parameter, parameter.DefaultValue);
            _ = CoerceValue(parameter, parameter.DefaultValue);
            return null;
        }
        catch (SqlQueryParameterException ex)
        {
            return $"Parameter '{parameter.Name}' defaultValue is invalid: {ex.Message}";
        }
    }

    private static Dictionary<string, string> ValidateSuppliedKeys(
        CompiledSqlQuery compiled,
        SqlQueryParameterValues? supplied)
    {
        var declared = compiled.Parameters
            .Select(static p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suppliedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (supplied is null)
        {
            return suppliedMap;
        }

        foreach (var (key, value) in supplied.Entries)
        {
            if (!declared.Contains(key))
            {
                throw InvalidParam($"Unknown SQL query parameter '{key}'.", key);
            }

            suppliedMap[key] = value;
        }

        return suppliedMap;
    }

    private static string ResolveRawValue(
        CompiledSqlQueryParameter parameter,
        Dictionary<string, string> suppliedMap)
    {
        if (suppliedMap.TryGetValue(parameter.Name, out var suppliedValue))
        {
            return suppliedValue;
        }

        if (parameter.DefaultValue is not null)
        {
            return parameter.DefaultValue;
        }

        throw InvalidParam(
            $"Required SQL query parameter '{parameter.Name}' was not supplied and has no default value.",
            parameter.Name);
    }

    private static void ValidateAgainstPattern(CompiledSqlQueryParameter parameter, string value)
    {
        if (value.Length > MetadataV2SqlQueryBinding.MaxParameterValueLength)
        {
            throw InvalidParam(
                $"Parameter '{parameter.Name}' exceeds maximum length of {MetadataV2SqlQueryBinding.MaxParameterValueLength} characters.",
                parameter.Name);
        }

        if (parameter.CompiledPattern is null)
        {
            return;
        }

        try
        {
            if (!parameter.CompiledPattern.IsMatch(value))
            {
                throw InvalidParam($"Parameter '{parameter.Name}' failed validation.", parameter.Name);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            throw InvalidParam($"Parameter '{parameter.Name}' validation timed out.", parameter.Name);
        }
    }

    private static object CoerceValue(CompiledSqlQueryParameter parameter, string rawValue)
        => parameter.DataType switch
        {
            SqlQueryParameterType.Text => rawValue,
            SqlQueryParameterType.Int => ParseInt(parameter.Name, rawValue),
            SqlQueryParameterType.BigInt => ParseBigInt(parameter.Name, rawValue),
            SqlQueryParameterType.Double => ParseDouble(parameter.Name, rawValue),
            SqlQueryParameterType.Boolean => ParseBoolean(parameter.Name, rawValue),
            SqlQueryParameterType.Uuid => ParseUuid(parameter.Name, rawValue),
            SqlQueryParameterType.Date => ParseDate(parameter.Name, rawValue),
            SqlQueryParameterType.TimestampTz => ParseTimestampTz(parameter.Name, rawValue),
            _ => throw InvalidParam($"Parameter '{parameter.Name}' has an unsupported data type.", parameter.Name)
        };

    private static int ParseInt(string name, string raw)
        => int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw InvalidType(name, "an integer");

    private static long ParseBigInt(string name, string raw)
        => long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw InvalidType(name, "a 64-bit integer");

    private static double ParseDouble(string name, string raw)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? parsed
            : throw InvalidType(name, "a finite number");

    private static bool ParseBoolean(string name, string raw)
        => bool.TryParse(raw, out var parsed)
            ? parsed
            : throw InvalidType(name, "a boolean");

    private static Guid ParseUuid(string name, string raw)
        => Guid.TryParse(raw, out var parsed)
            ? parsed
            : throw InvalidType(name, "a UUID");

    private static DateOnly ParseDate(string name, string raw)
        => DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : throw InvalidType(name, "an ISO-8601 date (YYYY-MM-DD)");

    private static DateTimeOffset ParseTimestampTz(string name, string raw)
        => DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : throw InvalidType(name, "an ISO-8601 timestamp");

    private static SqlQueryParameterException InvalidType(string name, string expected)
        => InvalidParam($"Parameter '{name}' must be {expected}.", name);

    private static SqlQueryParameterException InvalidParam(string message, string? name = null)
        => new(SqlQueryParameterException.InvalidViewParamCode, message, name);

    private static (string Key, string Value, int NextCursor) ReadViewParamPair(string raw, int start)
    {
        var state = new ViewParamPairScanner(raw, start);
        while (state.Index < raw.Length && !state.Finished)
        {
            state.Step();
        }

        if (!state.ReadingValue)
        {
            throw InvalidParam("Malformed viewparams: missing ':' separator.");
        }

        var key = state.KeyBuilder.ToString().Trim();
        if (string.IsNullOrEmpty(key))
        {
            throw InvalidParam("Malformed viewparams: parameter name cannot be empty.");
        }

        return (key, state.ValueBuilder.ToString(), state.Index);
    }

    private sealed class ViewParamPairScanner(string raw, int start)
    {
        public StringBuilder KeyBuilder { get; } = new();
        public StringBuilder ValueBuilder { get; } = new();
        public int Index { get; private set; } = start;
        public bool ReadingValue { get; private set; }
        public bool Finished { get; private set; }

        public void Step()
        {
            var current = raw[Index];
            if (current == '\\')
            {
                ReadEscapedChar();
                return;
            }

            if (current == ';')
            {
                if (!ReadingValue)
                {
                    throw InvalidParam("Malformed viewparams: expected 'key:value' pair.");
                }

                Index++;
                Finished = true;
                return;
            }

            if (current == ':' && !ReadingValue)
            {
                ReadingValue = true;
                Index++;
                return;
            }

            (ReadingValue ? ValueBuilder : KeyBuilder).Append(current);
            Index++;
        }

        private void ReadEscapedChar()
        {
            if (Index + 1 >= raw.Length)
            {
                throw InvalidParam("Malformed viewparams: trailing escape character.");
            }

            var escaped = raw[Index + 1];
            if (escaped is not ('\\' or ';' or ':'))
            {
                throw InvalidParam($"Malformed viewparams: unsupported escape sequence '\\{escaped}'.");
            }

            (ReadingValue ? ValueBuilder : KeyBuilder).Append(escaped);
            Index += 2;
        }
    }

    private sealed record OgcEntryCollectionContext(
        Dictionary<string, string> Values,
        Dictionary<string, string> Declared,
        IReadOnlySet<string>? ExcludedBareNames);

    private static void CollectOgcEntry(
        OgcEntryCollectionContext context,
        KeyValuePair<string, string?> entry)
    {
        var (rawKey, rawValue) = entry;
        if (rawKey.Equals("viewparams", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (rawKey.StartsWith(OgcParameterPrefix, StringComparison.OrdinalIgnoreCase))
        {
            AddOgcParameter(context.Values, rawKey[OgcParameterPrefix.Length..], rawValue);
            return;
        }

        if (context.Declared.TryGetValue(rawKey, out var canonicalName) &&
            context.ExcludedBareNames?.Contains(rawKey) != true)
        {
            AddOgcParameter(context.Values, canonicalName, rawValue);
        }
    }

    private static void AddOgcParameter(Dictionary<string, string> values, string name, string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw InvalidParam("SQL query parameter name cannot be empty.");
        }

        var value = rawValue ?? string.Empty;
        if (values.TryGetValue(name, out var existing) &&
            !string.Equals(existing, value, StringComparison.Ordinal))
        {
            throw InvalidParam($"Conflicting values supplied for SQL query parameter '{name}'.", name);
        }

        values[name] = value;
    }

    private static string? TryFindQueryKey(IReadOnlyDictionary<string, string?> queryValues, string name)
    {
        foreach (var (key, value) in queryValues)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }
}

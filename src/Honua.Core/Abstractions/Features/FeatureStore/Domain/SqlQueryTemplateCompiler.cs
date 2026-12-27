// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Domain;

public readonly record struct SqlTemplateSegment(string LiteralSql, int? ParameterIndex);

public sealed record CompiledSqlQueryParameter
{
    public required int Index { get; init; }
    public required string Name { get; init; }
    public required SqlQueryParameterType DataType { get; init; }
    public string? DefaultValue { get; init; }
    public string? ValidationPattern { get; init; }
    public Regex? CompiledPattern { get; init; }
}

public sealed record CompiledSqlQuery
{
    public required MetadataV2SqlQueryBinding Binding { get; init; }
    public required ImmutableArray<SqlTemplateSegment> Segments { get; init; }
    public required ImmutableArray<CompiledSqlQueryParameter> Parameters { get; init; }
    public required int EffectiveTimeoutMs { get; init; }
}

public static partial class SqlQueryTemplateCompiler
{
    public static readonly TimeSpan PatternMatchTimeout = TimeSpan.FromMilliseconds(50);

    public static IReadOnlyList<string> Validate(MetadataV2SqlQueryBinding? binding)
    {
        var (_, errors) = TryCompileCore(binding);
        return errors;
    }

    public static CompiledSqlQuery Compile(MetadataV2SqlQueryBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var (compiled, errors) = TryCompileCore(binding);
        if (compiled is null)
        {
            throw new InvalidOperationException(
                $"Invalid SQL query binding: {string.Join("; ", errors)}");
        }

        return compiled;
    }

    private static (CompiledSqlQuery? Compiled, IReadOnlyList<string> Errors) TryCompileCore(
        MetadataV2SqlQueryBinding? binding)
    {
        var errors = new List<string>();
        if (binding is null)
        {
            errors.Add("SQL query definition is required for a sql-query storage binding.");
            return (null, errors);
        }

        ValidateBasicShape(binding, errors);
        var (parameters, parameterIndexByName) = CompileParameters(binding.Parameters, errors);
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var (segments, sanitizedForSafety) = ParsePlaceholders(binding.Sql.Trim(), parameterIndexByName, errors);
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        if (SqlQuerySafetyRules.ValidateSqlTokens(sanitizedForSafety) is { } safetyError)
        {
            errors.Add(safetyError);
            return (null, errors);
        }

        var timeoutMs = binding.StatementTimeoutMs ?? MetadataV2SqlQueryBinding.DefaultServingTimeoutMs;
        var compiled = new CompiledSqlQuery
        {
            Binding = binding,
            Segments = segments,
            Parameters = parameters,
            EffectiveTimeoutMs = timeoutMs
        };
        return (compiled, errors);
    }

    private static void ValidateBasicShape(MetadataV2SqlQueryBinding binding, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(binding.Sql))
        {
            errors.Add("SQL query template cannot be empty.");
        }
        else if (binding.Sql.Length > MetadataV2SqlQueryBinding.MaxSqlLength)
        {
            errors.Add($"SQL query template cannot exceed {MetadataV2SqlQueryBinding.MaxSqlLength} characters.");
        }

        if (binding.Parameters.Count > MetadataV2SqlQueryBinding.MaxParameterCount)
        {
            errors.Add($"SQL query cannot declare more than {MetadataV2SqlQueryBinding.MaxParameterCount} parameters.");
        }

        if (binding.StatementTimeoutMs is < MetadataV2SqlQueryBinding.MinStatementTimeoutMs
            or > MetadataV2SqlQueryBinding.MaxStatementTimeoutMs)
        {
            errors.Add(
                $"SQL query statementTimeoutMs must be between {MetadataV2SqlQueryBinding.MinStatementTimeoutMs} and {MetadataV2SqlQueryBinding.MaxStatementTimeoutMs}.");
        }
    }

    private static (ImmutableArray<CompiledSqlQueryParameter> Parameters, Dictionary<string, int> IndexByName)
        CompileParameters(IReadOnlyList<SqlQueryParameterDefinition> definitions, List<string> errors)
    {
        var compiled = ImmutableArray.CreateBuilder<CompiledSqlQueryParameter>(definitions.Count);
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < definitions.Count; i++)
        {
            var (parameter, error) = CompileSingleParameter(definitions[i], i, indexByName);
            if (parameter is not null)
            {
                compiled.Add(parameter);
            }
            else if (error is not null)
            {
                errors.Add(error);
            }
        }

        return (compiled.ToImmutable(), indexByName);
    }

    private static (CompiledSqlQueryParameter? Parameter, string? Error) CompileSingleParameter(
        SqlQueryParameterDefinition definition,
        int index,
        Dictionary<string, int> indexByName)
    {
        if (definition is null || string.IsNullOrWhiteSpace(definition.Name) ||
            !ParameterNameRegex().IsMatch(definition.Name))
        {
            return (null, "SQL query parameter names must match ^[a-zA-Z_][a-zA-Z0-9_]{0,63}$.");
        }

        if (!indexByName.TryAdd(definition.Name, index))
        {
            return (null, $"Duplicate SQL query parameter '{definition.Name}'.");
        }

        if (!Enum.IsDefined(definition.DataType))
        {
            return (null, $"Parameter '{definition.Name}' declares an unsupported data type.");
        }

        var (regex, patternError) = CompileValidationPattern(definition);
        if (patternError is not null)
        {
            return (null, patternError);
        }

        var compiled = new CompiledSqlQueryParameter
        {
            Index = index,
            Name = definition.Name,
            DataType = definition.DataType,
            DefaultValue = definition.DefaultValue,
            ValidationPattern = definition.ValidationPattern,
            CompiledPattern = regex
        };

        if (definition.DefaultValue is not null &&
            SqlQueryParameterValidator.ValidateDefaultValue(compiled) is { } defaultError)
        {
            return (null, defaultError);
        }

        return (compiled, null);
    }

    private static (Regex? Pattern, string? Error) CompileValidationPattern(SqlQueryParameterDefinition definition)
    {
        if (string.IsNullOrEmpty(definition.ValidationPattern))
        {
            return (null, null);
        }

        if (definition.ValidationPattern.Length > MetadataV2SqlQueryBinding.MaxPatternLength)
        {
            return (null, $"Parameter '{definition.Name}' validationPattern exceeds {MetadataV2SqlQueryBinding.MaxPatternLength} characters.");
        }

        try
        {
            var anchored = $"^(?:{definition.ValidationPattern})$";
            var regex = new Regex(
                anchored,
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                PatternMatchTimeout);
            return (regex, null);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return (null, $"Parameter '{definition.Name}' validationPattern is invalid or unsupported by non-backtracking regex execution.");
        }
    }

    private static (ImmutableArray<SqlTemplateSegment> Segments, string SanitizedSql) ParsePlaceholders(
        string sql,
        Dictionary<string, int> parameterIndexByName,
        List<string> errors)
    {
        var state = new PlaceholderScanState(sql, parameterIndexByName);
        while (state.Index < sql.Length)
        {
            if (ScanNextTemplateUnit(state) is { } error)
            {
                errors.Add(error);
                return (ImmutableArray<SqlTemplateSegment>.Empty, string.Empty);
            }
        }

        state.Segments.Add(new SqlTemplateSegment(state.Literal.ToString(), null));
        return (state.Segments.ToImmutable(), state.Safety.ToString());
    }

    private static string? ScanNextTemplateUnit(PlaceholderScanState state)
    {
        var current = state.Sql[state.Index];
        if (current is '\'' or '"' or '$')
        {
            return ScanQuotedOrDollarUnit(state, current);
        }

        if (TryReadPlaceholder(state.Sql, state.Index) is { } placeholder)
        {
            if (!state.ParameterIndexByName.TryGetValue(placeholder.Name, out var parameterIndex))
            {
                return $"SQL query placeholder '{placeholder.Name}' is not declared in parameters.";
            }

            state.Segments.Add(new SqlTemplateSegment(state.Literal.ToString(), parameterIndex));
            state.Literal.Clear();
            state.Safety.Append(" NULL ");
            state.Index = placeholder.NextIndex;
            return null;
        }

        state.Literal.Append(current);
        state.Safety.Append(current);
        state.Index++;
        return null;
    }

    private static string? ScanQuotedOrDollarUnit(PlaceholderScanState state, char current)
    {
        var (next, error) = current switch
        {
            '\'' => SkipSingleQuoted(state.Sql, state.Index),
            '"' => SkipDoubleQuoted(state.Sql, state.Index),
            _ => SqlQuerySafetyRules.ConsumeDollarToken(state.Sql, state.Index)
        };
        if (error is not null)
        {
            return error;
        }

        var slice = state.Sql.AsSpan(state.Index, next - state.Index);
        state.Literal.Append(slice);
        state.Safety.Append(slice);
        state.Index = next;
        return null;
    }

    private static (int NextIndex, string? Error) SkipSingleQuoted(string sql, int index)
    {
        var next = SqlQuerySafetyRules.SkipQuotedLiteral(sql, index);
        return next < 0
            ? (-1, "SQL query template contains an unterminated string literal.")
            : (next, null);
    }

    private static (int NextIndex, string? Error) SkipDoubleQuoted(string sql, int index)
    {
        var (next, _, error) = SqlQuerySafetyRules.ReadQuotedIdentifier(sql, index);
        return (next, error);
    }

    private static (string Name, int NextIndex)? TryReadPlaceholder(string sql, int index)
        => sql[index] switch
        {
            '%' => TryReadPercentPlaceholder(sql, index),
            ':' => TryReadColonPlaceholder(sql, index),
            _ => null
        };

    private static (string Name, int NextIndex)? TryReadPercentPlaceholder(string sql, int index)
    {
        var start = index + 1;
        if (start >= sql.Length || !IsNameStart(sql[start]))
        {
            return null;
        }

        var cursor = start + 1;
        while (cursor < sql.Length && IsNamePart(sql[cursor]))
        {
            cursor++;
        }

        return cursor < sql.Length && sql[cursor] == '%'
            ? (sql[start..cursor], cursor + 1)
            : null;
    }

    private static (string Name, int NextIndex)? TryReadColonPlaceholder(string sql, int index)
    {
        if ((index > 0 && sql[index - 1] == ':') ||
            (index + 1 < sql.Length && sql[index + 1] == ':'))
        {
            return null;
        }

        var start = index + 1;
        if (start >= sql.Length || !IsNameStart(sql[start]))
        {
            return null;
        }

        var cursor = start + 1;
        while (cursor < sql.Length && IsNamePart(sql[cursor]))
        {
            cursor++;
        }

        return (sql[start..cursor], cursor);
    }

    private static bool IsNameStart(char ch) => char.IsAsciiLetter(ch) || ch == '_';

    private static bool IsNamePart(char ch) => char.IsAsciiLetterOrDigit(ch) || ch == '_';

    private sealed class PlaceholderScanState(string sql, Dictionary<string, int> parameterIndexByName)
    {
        public string Sql { get; } = sql;
        public Dictionary<string, int> ParameterIndexByName { get; } = parameterIndexByName;
        public ImmutableArray<SqlTemplateSegment>.Builder Segments { get; } = ImmutableArray.CreateBuilder<SqlTemplateSegment>();
        public StringBuilder Literal { get; } = new(sql.Length);
        public StringBuilder Safety { get; } = new(sql.Length);
        public int Index { get; set; }
    }

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterNameRegex();
}

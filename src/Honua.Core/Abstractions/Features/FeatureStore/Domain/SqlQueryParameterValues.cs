// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Honua.Core.Features.FeatureStore.Domain;

public sealed class SqlQueryParameterException(
    string errorCode,
    string message,
    string? parameterName = null)
    : ArgumentException(message)
{
    public const string InvalidViewParamCode = "invalid_viewparam";

    public string ErrorCode { get; } = errorCode;

    public string? ParameterName { get; } = parameterName;
}

public sealed class SqlQueryParameterValues : IEquatable<SqlQueryParameterValues>
{
    public static SqlQueryParameterValues Empty { get; } = new([]);

    private readonly ImmutableArray<KeyValuePair<string, string>> _entries;
    private readonly string _fingerprint;

    private SqlQueryParameterValues(ImmutableArray<KeyValuePair<string, string>> entries)
    {
        _entries = entries;
        _fingerprint = BuildCanonicalFingerprint(entries);
    }

    public ImmutableArray<KeyValuePair<string, string>> Entries => _entries;

    public bool IsEmpty => _entries.IsDefaultOrEmpty;

    public int Count => _entries.Length;

    public string ComputeFingerprint() => _fingerprint;

    public static SqlQueryParameterValues FromDictionary(IReadOnlyDictionary<string, string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return Empty;
        }

        var sorted = values
            .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
            .ToImmutableArray();
        return new SqlQueryParameterValues(sorted);
    }

    public string? GetValueOrDefault(string name)
    {
        foreach (var entry in _entries)
        {
            if (string.Equals(entry.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return entry.Value;
            }
        }

        return null;
    }

    public bool ContainsKey(string name) => GetValueOrDefault(name) is not null;

    public bool Equals(SqlQueryParameterValues? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null && string.Equals(_fingerprint, other._fingerprint, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => obj is SqlQueryParameterValues other && Equals(other);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(_fingerprint);

    private static string BuildCanonicalFingerprint(ImmutableArray<KeyValuePair<string, string>> entries)
    {
        if (entries.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var (key, value) in entries)
        {
            builder.Append(key.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(key)
                .Append('=')
                .Append(value.Length.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(value)
                .Append(';');
        }

        return builder.ToString();
    }
}

public sealed record ResolvedSqlQueryParameters(
    IReadOnlyList<object> TypedValues,
    SqlQueryParameterValues CanonicalValues,
    string Fingerprint);

public static class SqlQueryParameterScope
{
    private static readonly AsyncLocal<SqlQueryParameterValues?> CurrentValues = new();

    public static SqlQueryParameterValues? Current => CurrentValues.Value;

    public static IDisposable Push(SqlQueryParameterValues? values)
    {
        var previous = CurrentValues.Value;
        CurrentValues.Value = values;
        return new ScopeReset(previous);
    }

    private sealed class ScopeReset(SqlQueryParameterValues? previous) : IDisposable
    {
        public void Dispose() => CurrentValues.Value = previous;
    }
}

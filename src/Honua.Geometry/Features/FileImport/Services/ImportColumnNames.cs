// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using NetTopologySuite.Features;

namespace Honua.Core.Features.FileImport.Services;

// Ordinary source headers such as 'Site Address', 'Zip-Code' or '2020_POP' are not column names. Each is stored and
// published under a derived name: lower case, other characters as '_', a leading '_' before a digit, at most 63
// characters, and a numbered suffix when that name is taken. Upsert key columns keep their source spelling.
internal sealed partial class ImportColumnNames(IEnumerable<string>? keptNames = null)
{
    internal const int MaxColumns = 10_000;
    private const int MaxColumnNameLength = 63;
    private const int MaxTrackedNames = MaxColumns;
    private const int MaxReportedNames = 20;
    private const int MaxQuotedNameLength = 80;

    private readonly HashSet<string> _keptNames = new(keptNames ?? [], StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _published = new(StringComparer.Ordinal);
    private readonly HashSet<string> _taken = new(keptNames ?? [], StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Source, string Published)> _renamed = [];

    public async IAsyncEnumerable<IFeature> Publish(
        IAsyncEnumerable<IFeature> features,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var feature in features.WithCancellation(cancellationToken))
        {
            if (feature.Attributes is not null)
            {
                Rename(feature);
            }

            yield return feature;
        }
    }

    public IReadOnlyList<(string Source, string Published)> RenamedProperties => _renamed;

    // The name a source key seen so far is stored under.
    public string PublishedNameOf(string sourceName)
        => _published.TryGetValue(sourceName, out var published) && published is not null ? published : sourceName;

    public IReadOnlyList<string> Warnings()
    {
        var warnings = _renamed.Take(MaxReportedNames)
            .Select(static pair => $"Source property '{Quote(pair.Source)}' was published as '{pair.Published}', because {RenameReason(pair.Source, pair.Published)}.")
            .ToList();
        if (_renamed.Count > MaxReportedNames)
        {
            warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"{_renamed.Count - MaxReportedNames} more source properties were published under column-safe names."));
        }

        return warnings;
    }

    private static string RenameReason(string source, string published)
    {
        const string CharacterRule = "column names use ASCII letters, digits and underscores, start with a letter or underscore "
            + "and have at most 63 characters";
        if (ColumnNamePattern().IsMatch(source))
        {
            return $"column names ignore case and another source property already takes '{Quote(source)}'";
        }

        var stem = Stem(source);
        return string.Equals(stem, published, StringComparison.Ordinal)
            ? CharacterRule
            : $"{CharacterRule}, and another source property already takes '{stem}'";
    }

    private void Rename(IFeature feature)
    {
        var attributes = feature.Attributes;
        var names = attributes.GetNames();
        if (names.Length > MaxColumns)
        {
            throw new InvalidDataException(string.Create(
                CultureInfo.InvariantCulture,
                $"A feature has {names.Length:N0} attributes, more than the import limit of {MaxColumns:N0}."));
        }

        if (Array.TrueForAll(names, IsColumnName))
        {
            return;
        }

        var values = attributes.GetValues();
        var candidates = new CandidateNames(this, names);
        var targets = new string[names.Length];
        var targetCounts = new Dictionary<string, int>(names.Length, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < names.Length; index++)
        {
            targets[index] = PublishedName(names[index], candidates) ?? names[index];
            targetCounts[targets[index]] = targetCounts.GetValueOrDefault(targets[index]) + 1;
        }

        var renamed = new AttributesTable();
        for (var index = 0; index < names.Length; index++)
        {
            var target = targets[index];
            var kept = !renamed.Exists(target) && targetCounts[target] == 1;
            renamed.Add(kept ? target : names[index], values[index]);
        }

        feature.Attributes = renamed;
    }

    private bool IsColumnName(string name)
    {
        if (_published.TryGetValue(name, out var published))
        {
            return published is null;
        }

        if (_keptNames.Contains(name) || ColumnNamePattern().IsMatch(name) && !_taken.Contains(name))
        {
            Remember(name, null);
            return true;
        }

        return false;
    }

    // The name a source key is stored under, or null when it keeps its spelling. A key whose derived name another
    // key of the same feature already uses keeps its spelling, so no value is overwritten.
    private string? PublishedName(string name, CandidateNames candidates)
    {
        if (_published.TryGetValue(name, out var known))
        {
            return known;
        }

        if (IsColumnName(name))
        {
            return null;
        }

        var candidate = candidates.NextFree(Stem(name));
        Remember(name, candidate);
        if (_renamed.Count < MaxTrackedNames)
        {
            _renamed.Add((name, candidate));
        }

        return candidate;
    }

    // Finds free names for the keys of one feature. The names tried for a stem stay in use until the feature is
    // renamed, so each search continues where the last one for that stem ended.
    private sealed class CandidateNames(ImportColumnNames owner, string[] sourceNames)
    {
        private const int FirstSuffix = 2;

        private readonly HashSet<string> _used = new(sourceNames, StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _nextSuffixes = new(StringComparer.Ordinal);

        public string NextFree(string stem)
        {
            if (IsFree(stem))
            {
                _used.Add(stem);
                return stem;
            }

            var suffix = _nextSuffixes.GetValueOrDefault(stem, FirstSuffix);
            var candidate = WithSuffix(stem, suffix);
            while (!IsFree(candidate))
            {
                suffix++;
                candidate = WithSuffix(stem, suffix);
            }

            _nextSuffixes[stem] = suffix + 1;
            _used.Add(candidate);
            return candidate;
        }

        private bool IsFree(string candidate) => !owner._taken.Contains(candidate) && !_used.Contains(candidate);

        private static string WithSuffix(string stem, int suffix)
        {
            var tail = string.Create(CultureInfo.InvariantCulture, $"_{suffix}");
            return string.Concat(stem.AsSpan(0, Math.Min(stem.Length, MaxColumnNameLength - tail.Length)), tail);
        }
    }

    private void Remember(string name, string? published)
    {
        if (_published.Count >= MaxTrackedNames)
        {
            return;
        }

        _published[name] = published;
        _taken.Add(published ?? name);
    }

    private static string Stem(string name)
    {
        var builder = new StringBuilder(Math.Min(name.Length + 1, MaxColumnNameLength));
        foreach (var character in name.Trim().ToLowerInvariant())
        {
            builder.Append(char.IsAsciiLetterOrDigit(character) ? character : '_');
        }

        if (builder.Length == 0 || char.IsAsciiDigit(builder[0]))
        {
            builder.Insert(0, '_');
        }

        return builder.Length <= MaxColumnNameLength ? builder.ToString() : builder.ToString(0, MaxColumnNameLength);
    }

    private static string Quote(string name)
        => name.Length <= MaxQuotedNameLength ? name : string.Concat(name.AsSpan(0, MaxQuotedNameLength), "…");

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ColumnNamePattern();
}

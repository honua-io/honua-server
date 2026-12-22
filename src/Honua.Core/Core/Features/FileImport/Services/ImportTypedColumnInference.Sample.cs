// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

// A column stores numbers, dates, date-times or true/false when at least TypedSharePercent of its non-empty values in
// the first rows parse as that type, and at least one does. That decision is fixed before any row is stored: a
// later value that does not parse rejects its row and never turns the column back into text. Numbers with a
// leading zero, or with more digits than a number type holds exactly, are codes: a column holding one, in any row,
// is text. A column the target table already stores as a number stays one, so a later code rejects its row. A
// column that first appears after the sampled rows is typed from all its values, and is kept as text when they disagree.
internal sealed partial class ImportTypedColumnInference
{
    internal const int TypedSharePercent = 80;
    private const int MaxExamples = 3;
    private const int MaxQuotedValueLength = 40;

    // The database conversion of a typed number refuses longer text, which would store the value as empty.
    private const int MaxNumberTextLength = 64;

    private readonly Dictionary<string, ColumnTally> _sampled = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ColumnTally> _late = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Family> _decided = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _sampledSpellings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _sampledCaseCollisions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unreadableGeometryColumns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Value, int Row)> _codesInNumberColumns = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _keptNumberColumns = new(StringComparer.OrdinalIgnoreCase);
    private bool _sampleDecided;

    private enum Family
    {
        Empty,
        Number,
        Boolean,
        Date,
        Timestamp,
        Code,
        Text,
    }

    public void Sample(string name, object? value, int sourceRow)
    {
        if (!IsPromotableName(name))
        {
            return;
        }

        if (FamilyOf(value) is var family and not Family.Empty)
        {
            NoteSampledSpelling(name);
            Tally(_sampled, name)?.Add(family, value, sourceRow);
        }
    }

    // Columns that hold only the raw values of geometry a reader could not read, such as CSV coordinate columns on
    // rows without a point. They are text, and the geometry warning reports them, so they get no column warning.
    public void KeepUnreadableGeometryAsText(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            _unreadableGeometryColumns.Add(name);
        }
    }

    // Columns of the target table that already store numbers: the import cannot turn them into text.
    public void KeepNumberColumns(IEnumerable<string> names) => _keptNumberColumns.UnionWith(names);

    public void DecideSample()
    {
        // Names differing only by case are kept out of the typed columns later, so their values are not enforced.
        foreach (var (name, tally) in _sampled.Where(sampled => !_sampledCaseCollisions.Contains(sampled.Key)))
        {
            _decided[name] = tally.Decide();
        }

        foreach (var name in _unreadableGeometryColumns)
        {
            _decided[name] = Family.Text;
        }

        _sampleDecided = true;
    }

    // Why the value cannot be stored in its sampled column, or null when it can. A column that will not be
    // published, such as one whose name appeared in two spellings, stores nothing to enforce.
    public string? Mismatch(string name, object? value)
    {
        if (!_decided.TryGetValue(name, out var decided) || decided == Family.Text
            || _sampledSpellings.TryGetValue(name, out var spelling) && spelling != name
            || _columns.GetValueOrDefault(name) == Kind.Reject
            || FamilyOf(value) is var family && (family == Family.Empty || family == decided
                || decided == Family.Number && family == Family.Code && !_keptNumberColumns.Contains(name)))
        {
            return null;
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"Column '{name}' holds {QuoteValue(value)}, which is not {Singular(decided)}; the column stores {Plural(decided)} "
            + $"because at least {TypedSharePercent}% of its values are {Plural(decided)}.");
    }

    // The column type the sampled first rows decided, or null when no sampled value decided it. Numbers report as whole
    // numbers: a caller that needs whole numbers rejects the values that are not.
    internal string? SampledPostgresType(string name) => _decided.GetValueOrDefault(name) switch
    {
        Family.Number => "bigint",
        Family.Boolean => "boolean",
        Family.Date => "date",
        Family.Timestamp => "timestamp with time zone",
        Family.Code or Family.Text => "text",
        _ => null,
    };

    // Pass the columns the table publishes, so the warnings describe the stored types.
    public IReadOnlyList<string> ValueWarnings(IReadOnlyCollection<ImportTypedColumn> promoted)
    {
        var warnings = new List<string>();
        foreach (var column in promoted)
        {
            if (column.PostgresType != "text" && MissingValueWarning(column.Name) is { } missing)
            {
                warnings.Add(missing);
            }
            else if (column.PostgresType == "text" && KeptAsTextWarning(column.Name) is { } keptAsText)
            {
                warnings.Add(keptAsText);
            }

            if (column.PostgresType == "timestamp with time zone" && ZonelessTimestampWarning(column.Name) is { } zoneless)
            {
                warnings.Add(zoneless);
            }
        }

        return warnings;
    }

    private Kind ClassifyObserved(string name, object? value, int sourceRow)
    {
        if (NoteMissingValue(name, value))
        {
            return Kind.Null;
        }

        if (_sampleDecided && !_decided.ContainsKey(name) && IsPromotableName(name) && FamilyOf(value) is var family and not Family.Empty)
        {
            Tally(_late, name)?.Add(family, value, sourceRow);
        }

        if (_decided.GetValueOrDefault(name) == Family.Number && FamilyOf(value) == Family.Code)
        {
            _codesInNumberColumns.TryAdd(name, (QuoteValue(value), sourceRow));
        }

        var kind = Classify(value, preserveStringScalars, inferTemporalStrings);
        if (kind == Kind.Timestamp)
        {
            NoteZonelessTimestamp(name, value);
        }

        return kind;
    }

    private void NoteSampledSpelling(string name)
    {
        if (_sampledSpellings.TryGetValue(name, out var spelling))
        {
            if (spelling != name)
            {
                _sampledCaseCollisions.Add(name);
            }
        }
        else if (_sampledSpellings.Count < MaxTrackedNames)
        {
            _sampledSpellings[name] = name;
        }
    }

    private void KeepAsText(string name) => _decided[name] = Family.Text;

    private Kind DecidedKind(string name, Kind observed)
        => _decided.GetValueOrDefault(name) == Family.Text && observed is not Kind.Reject ? Kind.Text : observed;

    private string? KeptAsTextWarning(string name)
    {
        if (_unreadableGeometryColumns.Contains(name))
        {
            return null;
        }

        if (_decided.GetValueOrDefault(name) == Family.Text && _sampled.TryGetValue(name, out var sampled) && sampled.Best() is var (family, count) && count > 0 && sampled.Codes == 0)
        {
            var share = count == 1
                ? string.Create(CultureInfo.InvariantCulture, $"only 1 of {sampled.NonEmpty} non-empty values in the first rows is {Singular(family)}")
                : string.Create(CultureInfo.InvariantCulture, $"only {count} of {sampled.NonEmpty} non-empty values in the first rows are {Plural(family)}");
            return string.Create(CultureInfo.InvariantCulture,
                $"Column '{name}' was kept as text because {share}, "
                + $"below the {TypedSharePercent}% {ColumnKind(family)} column needs; values that are not include {sampled.Examples(family)}.");
        }

        if (_codesInNumberColumns.TryGetValue(name, out var code))
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"Column '{name}' was kept as text because a number column would change {code.Value} (row {code.Row}), "
                + $"which has a leading zero or more digits than a number type holds exactly.");
        }

        if (_late.TryGetValue(name, out var late) && late.Best() is var (lateFamily, lateCount) && lateCount > 0 && lateCount < late.NonEmpty)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"Column '{name}' first appears after the sampled rows and was kept as text because not all of its values are {Plural(lateFamily)}; "
                + $"values that are not include {late.Examples(lateFamily)}.");
        }

        return null;
    }

    private Family FamilyOf(object? value)
        => IsMissingValueMarker(value) ? Family.Empty : Classify(value, preserveStringScalars, inferTemporalStrings) switch
        {
            Kind.Bigint or Kind.WideBigint or Kind.Double => value is string { Length: > MaxNumberTextLength } ? Family.Text : Family.Number,
            Kind.Boolean => Family.Boolean,
            Kind.Date => Family.Date,
            Kind.Timestamp => Family.Timestamp,
            Kind.Text => value is string text && FloatPattern().IsMatch(text) ? Family.Code : Family.Text,
            _ => Family.Empty,
        };

    private static ColumnTally? Tally(Dictionary<string, ColumnTally> tallies, string name)
    {
        if (!tallies.TryGetValue(name, out var tally) && tallies.Count < MaxColumns)
        {
            tally = new ColumnTally();
            tallies[name] = tally;
        }

        return tally;
    }

    private static string ColumnKind(Family family) => family switch
    {
        Family.Number => "a number",
        Family.Boolean => "a true/false",
        Family.Date => "a date",
        _ => "a date and time",
    };

    private static string Singular(Family family) => family switch
    {
        Family.Number => "a number",
        Family.Boolean => "true or false",
        Family.Date => "a date (yyyy-mm-dd)",
        _ => "a date and time",
    };

    private static string Plural(Family family) => family switch
    {
        Family.Number => "numbers",
        Family.Boolean => "true/false values",
        Family.Date => "dates",
        _ => "dates and times",
    };

    private static string QuoteValue(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        return text.Length <= MaxQuotedValueLength ? $"'{text}'" : $"'{text[..MaxQuotedValueLength]}...'";
    }

    private sealed class ColumnTally
    {
        private readonly Dictionary<Family, int> _counts = [];
        private readonly List<(Family Family, string Value, int Row)> _examples = [];

        public int NonEmpty { get; private set; }

        public int Codes => _counts.GetValueOrDefault(Family.Code);

        public void Add(Family family, object? value, int sourceRow)
        {
            NonEmpty++;
            _counts[family] = _counts.GetValueOrDefault(family) + 1;
            if (_examples.Count(example => example.Family == family) < MaxExamples)
            {
                _examples.Add((family, QuoteValue(value), sourceRow));
            }
        }

        public (Family Family, int Count) Best()
            => _counts.Where(static pair => pair.Key is not (Family.Code or Family.Text))
                .Select(static pair => (pair.Key, pair.Value))
                .DefaultIfEmpty((Family.Text, 0))
                .MaxBy(static pair => pair.Item2);

        public Family Decide()
        {
            var (family, count) = Best();
            return count > 0 && Codes == 0 && count * 100 >= TypedSharePercent * NonEmpty ? family : Family.Text;
        }

        public string Examples(Family typed)
            => string.Join(", ", _examples.Where(example => example.Family != typed).Take(MaxExamples)
                .Select(static example => example.Row > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{example.Value} (row {example.Row})")
                    : example.Value));
    }
}

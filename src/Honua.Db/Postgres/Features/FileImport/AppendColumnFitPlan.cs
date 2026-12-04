// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Db.Postgres.Features.FileImport;

// An appended value that the existing column cannot hold is never stored as empty without a word.
// Missing-value markers become empty and are counted. Numbers that a whole-number column cannot hold
// widen it to decimal numbers when every number keeps its digits, which is the type one import of all the
// rows would have chosen. Anything else refuses the append and names the column, the count and the
// first features.
internal sealed class AppendColumnFitPlan
{
    private readonly List<string> _refusals = [];
    private readonly List<string> _widenings = [];

    private AppendColumnFitPlan()
    {
    }

    public List<string> ColumnsToWidenToDecimal { get; } = [];

    public List<string> Warnings { get; } = [];

    public static AppendColumnFitPlan From(IEnumerable<AppendColumnFit> fits)
    {
        var plan = new AppendColumnFitPlan();
        foreach (var fit in fits)
        {
            plan.Add(fit);
        }

        return plan;
    }

    public void ThrowIfRefused()
    {
        if (_refusals.Count > 0)
        {
            throw new InvalidDataException(
                "Nothing was appended because some values do not fit the existing columns: "
                + string.Join("; ", _refusals)
                + ". Correct those values, or replace the dataset so the column types follow the new file.");
        }
    }

    // A direct write cannot widen a column, so values that would widen one are refused too.
    public void ThrowIfDirectWriteRefused()
    {
        if (_refusals.Count + _widenings.Count > 0)
        {
            throw new InvalidDataException(
                "The import stopped before writing these rows because some values do not fit the existing columns: "
                + string.Join("; ", _refusals.Concat(_widenings))
                + ". Correct those values, or replace the dataset so the column types follow the new file."
                + (_widenings.Count > 0
                    ? " Appending the rows instead changes a whole-number column to decimal numbers when every value stays exact."
                    : string.Empty));
        }
    }

    private void Add(AppendColumnFit fit)
    {
        if (fit.MissingMarkers > 0)
        {
            Warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"Column '{fit.Column}': {fit.MissingMarkers} value(s) such as '{fit.MissingExample}' mark a missing value and were stored as empty (NULL)."));
        }

        if (fit.Examples.Count == 0)
        {
            return;
        }

        var examples = string.Join(", ", fit.Examples.Select(example => string.Create(
            CultureInfo.InvariantCulture, $"'{example.Value}' (feature {example.Feature})")));
        var refusal = string.Create(CultureInfo.InvariantCulture,
            $"column '{fit.Column}' holds {Describe(fit.PostgresType)}, and {fit.Misfits} value(s) do not fit, first {examples}");
        if (WidensToDecimal(fit))
        {
            _widenings.Add(refusal);
            ColumnsToWidenToDecimal.Add(fit.Column);
            Warnings.Add(string.Create(CultureInfo.InvariantCulture,
                $"Column '{fit.Column}' now holds decimal numbers instead of whole numbers, because {fit.Misfits} appended value(s) such as '{fit.Examples[0].Value}' are not whole numbers; published layers follow."));
            return;
        }

        _refusals.Add(refusal);
    }

    private static bool WidensToDecimal(AppendColumnFit fit)
        => fit.PostgresType == "bigint"
           && fit.ExactDecimalMisfits == fit.Misfits
           && fit.InexactNumbers == 0;

    private static string Describe(string postgresType) => postgresType switch
    {
        "bigint" => "whole numbers",
        "double precision" => "decimal numbers",
        "boolean" => "true/false values",
        "date" => "dates",
        "timestamp with time zone" => "dates and times",
        _ => "text"
    };
}

internal sealed record AppendColumnFit
{
    public required string Column { get; init; }

    public required string PostgresType { get; init; }

    public int MissingMarkers { get; init; }

    public string? MissingExample { get; init; }

    public int Misfits { get; init; }

    public int ExactDecimalMisfits { get; init; }

    // Numbers, live and appended, whose digits a decimal (double) column would round.
    public int InexactNumbers { get; init; }

    public IReadOnlyList<AppendMisfitValue> Examples { get; init; } = [];
}

internal sealed record AppendMisfitValue(long Feature, string Value);

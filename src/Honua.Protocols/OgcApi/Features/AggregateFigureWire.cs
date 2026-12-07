// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Protocols.Ogc.Api.Features.Models;

namespace Honua.Protocols.Ogc.Api.Features;

// The figure a wire spec names, or why the wire cannot express it.
internal sealed record AggregateFigureParse(FeatureFigureRequest? Request, string? Error);

// Maps the aggregate request and response between their JSON names and the shared figure batch.
internal static class AggregateFigureWire
{
    private const int MaxFigureNameLength = 64;
    private const string StatusOk = "ok";
    private const string StatusError = "error";
    private const string UnknownKind = "unknown";

    private static readonly FrozenDictionary<string, FeatureFigureKind> KindsByName =
        new Dictionary<string, FeatureFigureKind>(StringComparer.Ordinal)
        {
            ["count"] = FeatureFigureKind.Count,
            ["sum"] = FeatureFigureKind.Sum,
            ["mean"] = FeatureFigureKind.Mean,
            ["min"] = FeatureFigureKind.Min,
            ["max"] = FeatureFigureKind.Max,
            ["distinct"] = FeatureFigureKind.Distinct,
            ["grouped-count"] = FeatureFigureKind.GroupedCount,
            ["histogram"] = FeatureFigureKind.Histogram,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<FeatureFigureKind, string> NamesByKind =
        KindsByName.ToFrozenDictionary(pair => pair.Value, pair => pair.Key);

    private static readonly FrozenDictionary<string, FeatureFigureOrder> OrdersByName =
        new Dictionary<string, FeatureFigureOrder>(StringComparer.Ordinal)
        {
            ["count-desc"] = FeatureFigureOrder.CountDescending,
            ["count-asc"] = FeatureFigureOrder.CountAscending,
            ["value-asc"] = FeatureFigureOrder.ValueAscending,
            ["value-desc"] = FeatureFigureOrder.ValueDescending,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static bool IsValidFigureName(string name)
        => name.Length is > 0 and <= MaxFigureNameLength
            && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    public static AggregateFigureParse ToRequest(string name, AggregateFigureSpec? spec)
    {
        if (spec?.Kind is null || !KindsByName.TryGetValue(spec.Kind, out var kind))
        {
            return new AggregateFigureParse(null, $"kind must be one of: {string.Join(", ", KindsByName.Keys)}.");
        }

        FeatureFigureOrder? order = null;
        if (spec.OrderBy is not null)
        {
            if (!OrdersByName.TryGetValue(spec.OrderBy, out var parsedOrder))
            {
                return new AggregateFigureParse(null, $"orderBy must be one of: {string.Join(", ", OrdersByName.Keys)}.");
            }

            order = parsedOrder;
        }

        return new AggregateFigureParse(
            new FeatureFigureRequest(name, kind)
            {
                Field = spec.Field,
                Limit = spec.Limit,
                Order = order,
                Bins = spec.Bins,
                Min = spec.Min,
                Max = spec.Max,
            },
            null);
    }

    public static AggregateFigureResult InvalidFigure(string? requestedKind, string message)
        => Failed(
            requestedKind is not null && KindsByName.ContainsKey(requestedKind) ? requestedKind : UnknownKind,
            FeatureFigureErrorCodes.InvalidFigure,
            message);

    public static AggregateFigureResult ToResult(FeatureFigureOutcome outcome)
    {
        var kind = NamesByKind[outcome.Kind];
        return outcome switch
        {
            ScalarFigureOutcome scalar => Ok(kind) with { Value = scalar.Value },
            GroupedFigureOutcome grouped => Ok(kind) with
            {
                Groups = grouped.Groups.Select(group => new AggregateGroup(group.Value, group.Count)).ToArray(),
                Truncated = grouped.Truncated,
                OtherCount = grouped.OtherCount,
            },
            DistinctFigureOutcome distinct => Ok(kind) with { Values = distinct.Values.ToArray(), Truncated = distinct.Truncated },
            HistogramFigureOutcome histogram => Ok(kind) with
            {
                Bins = histogram.Bins.Select(bin => new AggregateBin(bin.Min, bin.Max, bin.Count)).ToArray(),
            },
            FailedFigureOutcome failed => Failed(kind, failed.Error.Code, failed.Error.Message),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome.GetType().Name, "Unknown figure outcome."),
        };
    }

    private static AggregateFigureResult Ok(string kind) => new() { Kind = kind, Status = StatusOk };

    private static AggregateFigureResult Failed(string kind, string code, string message) => new()
    {
        Kind = kind,
        Status = StatusError,
        Error = new AggregateFigureError(code, message),
    };
}

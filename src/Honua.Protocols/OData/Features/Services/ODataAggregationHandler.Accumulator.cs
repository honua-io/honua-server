// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed record ODataAggregationRequest(
    int LayerId,
    MetadataV2Object Resource,
    string ApplyExpression)
{
    public string BaseUrl { get; init; } = string.Empty;
    public string? Filter { get; init; }
    public int? PublicLayerId { get; init; }
    public BoundingBox? Bbox { get; init; }
}

internal sealed partial class ODataAggregationHandler
{
    [RequiresPublishedLayerScope]
    public Task<ODataAggregationResult> ProcessAggregationAsync(
        ODataAggregationRequest request,
        CancellationToken cancellationToken)
        => ExecuteAggregationAsync(request, cancellationToken);

    private sealed class AggregateAccumulator
    {
        public AggregateAccumulator(AggregateExpression expression)
        {
            Field = expression.Field;
            Alias = expression.Alias;
            Function = expression.Function.ToLowerInvariant();
        }

        public string Field { get; }
        public string Alias { get; }
        public string Function { get; }

        private double _sum;
        private long _count;
        private object? _minValue;
        private object? _maxValue;
        private HashSet<string>? _distinct;

        public void Add(object? value)
        {
            if (value is null)
            {
                return;
            }

            switch (Function)
            {
                case "count":
                    _count++;
                    return;
                case "countdistinct":
                    _distinct ??= new HashSet<string>(StringComparer.Ordinal);
                    _distinct.Add(GetDistinctKey(value));
                    return;
                case "min":
                case "max":
                    UpdateExtremum(value);
                    return;
            }

            if (NumericValue(value) is { } number)
            {
                AddNumber(number);
            }
        }

        private void UpdateExtremum(object value)
        {
            _count++;
            var candidate = value is string text && ODataDecimalText.Parse(text) is { } exact ? (object)exact : value;
            var current = Function == "min" ? _minValue : _maxValue;
            if (current is null)
            {
                AssignExtremum(value);
                return;
            }

            var currentComparable = current is string textCurrent && ODataDecimalText.Parse(textCurrent) is { } exactCurrent
                ? (object)exactCurrent
                : current;
            var comparison = ODataApplyResultShaper.ResultValueComparer.Instance.Compare(candidate, currentComparable);
            if ((Function == "min" && comparison < 0) || (Function == "max" && comparison > 0))
            {
                AssignExtremum(value);
            }
        }

        private void AssignExtremum(object value)
        {
            if (Function == "min")
            {
                _minValue = value;
            }
            else
            {
                _maxValue = value;
            }
        }

        private void AddNumber(double number)
        {
            _count++;
            switch (Function)
            {
                case "sum":
                case "avg":
                case "average":
                    _sum += number;
                    break;
                default:
                    throw new ArgumentException($"Unsupported aggregate function: {Function}");
            }
        }

        [SuppressMessage("Performance", "CA1859:Use concrete types when possible")]
        public object? GetResult()
        {
            return Function switch
            {
                "sum" => _count == 0 || !double.IsFinite(_sum) ? null : _sum,
                "avg" or "average" => _count == 0 || !double.IsFinite(_sum / _count) ? null : _sum / _count,
                "min" => _count == 0 ? null : _minValue,
                "max" => _count == 0 ? null : _maxValue,
                "count" => _count,
                "countdistinct" => _distinct?.Count ?? 0,
                _ => throw new ArgumentException($"Unsupported aggregate function: {Function}")
            };
        }
    }
}

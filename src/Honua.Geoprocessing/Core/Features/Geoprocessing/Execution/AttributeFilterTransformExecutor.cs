// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class AttributeFilterTransformExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "transform.attribute-filter";

    protected override string ProcessId => HandledProcessId;

    protected override async IAsyncEnumerable<IFeature> ApplyStream(
        IAsyncEnumerable<IFeature> source,
        StepInputReader inputs,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var field = inputs.Require("field");
        var op = inputs.GetOrDefault("op", "eq");
        var value = inputs.GetRawOrNull("value");

        await foreach (var feature in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Matches(feature, field, op, value))
            {
                yield return feature;
            }
        }
    }

    private static bool Matches(IFeature feature, string field, string op, string? value)
    {
        var attributes = feature.Attributes;
        var present = attributes is not null && attributes.Exists(field);

        if (string.Equals(op, "exists", StringComparison.OrdinalIgnoreCase))
        {
            return present;
        }

        if (!present)
        {
            return false;
        }

        var actual = attributes!.GetOptionalValue(field);

        return op.ToLowerInvariant() switch
        {
            "eq" => ValueEquals(actual, value),
            "neq" => !ValueEquals(actual, value),
            "contains" => actual?.ToString()?.Contains(value ?? "", StringComparison.OrdinalIgnoreCase) ?? false,
            "gt" => CompareNumeric(actual, value) is int cgt && cgt > 0,
            "gte" => CompareNumeric(actual, value) is int cgte && cgte >= 0,
            "lt" => CompareNumeric(actual, value) is int clt && clt < 0,
            "lte" => CompareNumeric(actual, value) is int clte && clte <= 0,
            _ => throw new TransformInputException($"attribute-filter operator '{op}' is not supported.")
        };
    }

    private static bool ValueEquals(object? actual, string? expected)
        => actual is bool actualFlag
            ? bool.TryParse(expected, out var expectedFlag) && actualFlag == expectedFlag
            : string.Equals(
                Convert.ToString(actual, CultureInfo.InvariantCulture),
                expected,
                StringComparison.Ordinal);

    private static int? CompareNumeric(object? actual, string? expected)
    {
        if (!TryToDouble(actual, out var a) ||
            !double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ||
            double.IsNaN(a) ||
            double.IsNaN(b))
        {
            // Non-numeric or NaN operands never satisfy an ordered numeric comparison: return null so
            // all call sites (lt/lte/gt/gte) evaluate to false rather than matching via double.NaN.CompareTo.
            return null;
        }

        return a.CompareTo(b);
    }

    private static bool TryToDouble(object? value, out double result)
    {
        switch (value)
        {
            case null:
                result = 0;
                return false;
            case double d:
                result = d;
                return true;
            case long l:
                result = l;
                return true;
            case int i:
                result = i;
                return true;
            default:
                return double.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out result);
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

internal sealed class PivotTransformExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "transform.pivot";

    protected override string ProcessId => HandledProcessId;

    protected override List<IFeature> Apply(
        FeatureCollection source,
        StepInputReader inputs,
        CancellationToken cancellationToken)
    {
        var groupBy = inputs.TryGet("groupBy", out var g) && !string.IsNullOrWhiteSpace(g)
            ? SplitDistinctColumns(g!)
            : Array.Empty<string>();
        var pivotField = inputs.Require("pivotField");
        var valueField = inputs.Require("valueField");
        var prefix = inputs.GetRawOrDefault("prefix", string.Empty);

        var groups = new Dictionary<string, PivotGroup>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var attributes = feature.Attributes ?? new AttributesTable();
            var key = BuildKey(attributes, groupBy);
            if (!groups.TryGetValue(key, out var group))
            {
                group = new PivotGroup(feature, attributes, groupBy);
                groups[key] = group;
                order.Add(key);
            }

            if (!attributes.Exists(pivotField))
            {
                continue;
            }

            var column = Convert.ToString(attributes.GetOptionalValue(pivotField), CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(column))
            {
                continue;
            }

            var value = attributes.Exists(valueField) ? attributes.GetOptionalValue(valueField) : null;
            group.Set(prefix + column, value);
        }

        var output = new List<IFeature>(groups.Count);
        foreach (var key in order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Add(groups[key].Build());
        }

        return output;
    }

    internal static string[] SplitDistinctColumns(string columns)
        => columns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    // Each value is length-prefixed and null has its own marker, so no value text can imitate a column boundary.
    internal static string BuildKey(IAttributesTable attributes, string[] groupBy)
    {
        var sb = new StringBuilder();
        foreach (var column in groupBy)
        {
            var value = attributes.Exists(column) ? attributes.GetOptionalValue(column) : null;
            if (value is null)
            {
                sb.Append('~');
                continue;
            }

            var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            sb.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text);
        }

        return sb.ToString();
    }

    private sealed class PivotGroup
    {
        private readonly NetTopologySuite.Geometries.Geometry? _geometry;
        private readonly string[] _groupBy;
        private readonly object?[] _groupValues;
        private readonly Dictionary<string, object?> _cells = new(StringComparer.Ordinal);

        public PivotGroup(IFeature first, IAttributesTable attributes, string[] groupBy)
        {
            _geometry = first.Geometry;
            _groupBy = groupBy;
            _groupValues = new object?[groupBy.Length];
            for (var i = 0; i < groupBy.Length; i++)
            {
                _groupValues[i] = attributes.Exists(groupBy[i]) ? attributes.GetOptionalValue(groupBy[i]) : null;
            }
        }

        public void Set(string column, object? value) => _cells[column] = value;

        public Feature Build()
        {
            var table = new AttributesTable();
            for (var i = 0; i < _groupBy.Length; i++)
            {
                table.Add(_groupBy[i], _groupValues[i]);
            }

            foreach (var (column, value) in _cells)
            {
                if (table.Exists(column))
                {
                    table[column] = value;
                }
                else
                {
                    table.Add(column, value);
                }
            }

            return new Feature(_geometry, table);
        }
    }
}

internal sealed class UnpivotTransformExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "transform.unpivot";

    protected override string ProcessId => HandledProcessId;

    protected override List<IFeature> Apply(
        FeatureCollection source,
        StepInputReader inputs,
        CancellationToken cancellationToken)
    {
        var fields = inputs.Require("fields")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (fields.Length == 0)
        {
            throw new TransformInputException("'fields' must list at least one column to unpivot");
        }

        var keep = inputs.TryGet("keep", out var k) && !string.IsNullOrWhiteSpace(k)
            ? PivotTransformExecutor.SplitDistinctColumns(k!)
            : Array.Empty<string>();
        var nameField = inputs.GetOrDefault("nameField", "name");
        var valueField = inputs.GetOrDefault("valueField", "value");
        var dropNulls = string.Equals(inputs.GetOrDefault("dropNulls", "false"), "true", StringComparison.OrdinalIgnoreCase);

        var output = new List<IFeature>(source.Count);
        foreach (var feature in source)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var attributes = feature.Attributes ?? new AttributesTable();
            foreach (var field in fields)
            {
                var value = attributes.Exists(field) ? attributes.GetOptionalValue(field) : null;
                if (dropNulls && value is null)
                {
                    continue;
                }

                var table = new AttributesTable();
                foreach (var name in keep)
                {
                    table.Add(name, attributes.Exists(name) ? attributes.GetOptionalValue(name) : null);
                }

                OverlayExecutorSupport.Upsert(table, nameField, field);
                OverlayExecutorSupport.Upsert(table, valueField, value);
                output.Add(new Feature(feature.Geometry, table));
            }
        }

        return output;
    }
}

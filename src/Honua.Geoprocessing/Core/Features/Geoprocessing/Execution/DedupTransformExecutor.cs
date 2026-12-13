// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;

namespace Honua.Geoprocessing.Execution;

// Seen keys are 128-bit digests for both the in-memory set and the spill file, so equality is digest-level rather than byte-for-byte.
internal sealed class DedupTransformExecutor(
    IOptionsMonitor<GeoprocessingExecutorOptions> options)
    : FeatureCollectionTransformExecutor(options)
{
    internal const string HandledProcessId = "transform.dedup";

    // Unit-separator control char between key parts so distinct field boundaries never
    // collide (for example {"ab","c"} versus {"a","bc"}).
    private const char Separator = '\u001F';
    // NullMarker: U+001E (escape prefix) + U+0000 (NUL). Provably out-of-band in the
    // key encoding: EscapeKeyComponent emits U+001E only before U+001E or U+001F,
    // never before NUL, so no serialized attribute value can produce this sequence.
    private const string NullMarker = "\u001E\u0000";

    protected override string ProcessId => HandledProcessId;

    protected override async IAsyncEnumerable<IFeature> ApplyStream(
        IAsyncEnumerable<IFeature> source,
        StepInputReader inputs,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (keys, useGeometry) = ReadKeySpec(inputs);
        using var seen = new SpillableKeySet();

        await foreach (var feature in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var key = BuildKey(feature, keys, useGeometry);
            if (seen.Add(key))
            {
                yield return feature;
            }
        }
    }

    private static string BuildKey(IFeature feature, IReadOnlyList<string> keys, bool useGeometry)
    {
        var builder = new StringBuilder();
        var attributes = feature.Attributes;

        // Not a .Select(...) candidate: each iteration appends two StringBuilder
        // segments (the escaped value and the field separator) rather than mapping to
        // a single projected value, so a LINQ projection wouldn't simplify this.
        foreach (var field in keys)
        {
            string? raw = null;
            if (attributes is not null && attributes.Exists(field))
            {
                var value = attributes.GetOptionalValue(field);
                if (value is not null)
                {
                    raw = Convert.ToString(value, CultureInfo.InvariantCulture);
                }
            }

            // Use the out-of-band NullMarker so a no-break-space or empty-string attribute value
            // cannot collide with the null representation (Convert.ToString(null) returns "").
            builder.Append(raw is not null ? StatisticsSupport.EscapeKeyComponent(raw) : NullMarker);
            builder.Append(Separator);
        }

        if (useGeometry)
        {
            var geometry = feature.Geometry;
            if (geometry is null || geometry.IsEmpty)
            {
                builder.Append(NullMarker);
            }
            else
            {
                builder.Append(geometry.Normalized().AsText());
            }
        }

        return builder.ToString();
    }

    private static (IReadOnlyList<string> Keys, bool UseGeometry) ReadKeySpec(StepInputReader inputs)
    {
        var useGeometry = inputs.TryGet("geometry", out var rawGeometry)
            && bool.TryParse(rawGeometry, out var parsed) && parsed;

        string[] keys = [];
        if (inputs.TryGet("keys", out var rawKeys) && !string.IsNullOrWhiteSpace(rawKeys))
        {
            keys = rawKeys!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        if (keys.Length == 0 && !useGeometry)
        {
            throw new TransformInputException(
                "requires a 'keys' attribute list, 'geometry=true', or both.");
        }

        return (keys, useGeometry);
    }
}

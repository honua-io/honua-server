// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Infrastructure.Helpers;

internal static class TemporalExtentHelpers
{
    // A truncated maximum would exclude the row that holds the layer's actual maximum, because the database compares timestamps at full precision.
    public static string FormatOgcTemporalValue(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        var format = utc.Ticks % TimeSpan.TicksPerSecond == 0
            ? "yyyy-MM-ddTHH:mm:ss'Z'"
            : "yyyy-MM-ddTHH:mm:ss.fffffff'Z'";
        return utc.ToString(format, CultureInfo.InvariantCulture);
    }


    internal readonly record struct MetadataV2TemporalRange(
        string StartFieldName,
        string? EndFieldName,
        DateTimeOffset? Min,
        DateTimeOffset? Max,
        bool HasExtent);

    internal readonly record struct MetadataV2TemporalFieldSelection(
        string StartFieldName,
        string? EndFieldName);

    public static bool HasOptInTemporalFields(MetadataV2Object resource)
        => TryResolveOptInTemporalFieldsV2(resource, out _);

    public static bool TryResolveOptInTemporalFieldsV2(
        MetadataV2Object resource,
        out MetadataV2TemporalFieldSelection selection)
    {
        ArgumentNullException.ThrowIfNull(resource);
        selection = default;

        var fields = resource.ReadTemporalFields();
        if (string.IsNullOrWhiteSpace(fields.StartTimeField))
        {
            return false;
        }

        var startName = FindVisibleSchemaTemporalField(resource, fields.StartTimeField);
        if (startName is null)
        {
            return false;
        }

        string? endName = null;
        if (!string.IsNullOrWhiteSpace(fields.EndTimeField))
        {
            endName = FindVisibleSchemaTemporalField(resource, fields.EndTimeField);
            if (endName is null)
            {
                return false;
            }
        }

        selection = new MetadataV2TemporalFieldSelection(startName, endName);
        return true;
    }

    // Resolves configured temporal fields including publisher-hidden schema fields, for
    // server-built predicates where caller filters are validated separately against visible fields.
    public static MetadataV2TemporalFieldSelection? ResolveConfiguredTemporalFieldsV2(MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var fields = resource.ReadTemporalFields();
        if (string.IsNullOrWhiteSpace(fields.StartTimeField))
        {
            return null;
        }

        var startName = FindMatchingTemporalField(resource.SchemaFields, fields.StartTimeField);
        if (startName is null)
        {
            return null;
        }

        string? endName = null;
        if (!string.IsNullOrWhiteSpace(fields.EndTimeField))
        {
            endName = FindMatchingTemporalField(resource.SchemaFields, fields.EndTimeField);
            if (endName is null)
            {
                return null;
            }
        }

        return new MetadataV2TemporalFieldSelection(startName, endName);
    }

    private static string? FindVisibleSchemaTemporalField(MetadataV2Object resource, string fieldName)
        => FindMatchingTemporalField(resource.SchemaFields.Where(static field => !field.Hidden), fieldName);

    private static string? FindMatchingTemporalField(IEnumerable<MetadataV2Field> fields, string fieldName)
        => fields.FirstOrDefault(field =>
            string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase) &&
            field.Type is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.Time
                or MetadataV2FieldType.TimestampOffset)?.Name;

    [RequiresPublishedLayerScope]
    public static async Task<MetadataV2TemporalRange?> TryResolveTemporalRangeV2Async(
        MetadataV2Object resource,
        int layerIndex,
        IFeatureReader featureReader,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(featureReader);

        var configured = resource.ReadTemporalFields();
        if (string.IsNullOrWhiteSpace(configured.StartTimeField))
        {
            return null;
        }

        // Query the extent under the schema's spelling of each field, as the time filter already does:
        // attribute keys and storage columns are case-sensitive, the configured names are not.
        var fields = (
            StartTimeField: ResolveSchemaFieldName(resource, configured.StartTimeField),
            EndTimeField: string.IsNullOrWhiteSpace(configured.EndTimeField)
                ? configured.EndTimeField
                : ResolveSchemaFieldName(resource, configured.EndTimeField));

        var startPropertyType = ResolveSchemaPropertyType(resource, fields.StartTimeField);
        TemporalExtentResult? startExtent;
        try
        {
            startExtent = await featureReader.GetTemporalExtentAsync(
                layerIndex,
                fields.StartTimeField,
                startPropertyType,
                cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return null;
        }

        TemporalExtentResult? endExtent = null;
        if (!string.IsNullOrWhiteSpace(fields.EndTimeField) &&
            !string.Equals(fields.EndTimeField, fields.StartTimeField, StringComparison.OrdinalIgnoreCase))
        {
            var endPropertyType = ResolveSchemaPropertyType(resource, fields.EndTimeField);
            try
            {
                endExtent = await featureReader.GetTemporalExtentAsync(
                    layerIndex,
                    fields.EndTimeField,
                    endPropertyType,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }

        var min = startExtent?.Start;
        var max = TemporalExtentResult.LatestOf(startExtent, endExtent);

        var hasExtent = startExtent != null || endExtent != null;
        return new MetadataV2TemporalRange(
            fields.StartTimeField,
            fields.EndTimeField,
            min,
            max,
            hasExtent);
    }

    private static string ResolveSchemaFieldName(MetadataV2Object resource, string fieldName)
        => FindVisibleSchemaTemporalField(resource, fieldName) ?? fieldName;

    private static TemporalPropertyType ResolveSchemaPropertyType(MetadataV2Object resource, string fieldName)
    {
        foreach (var field in resource.SchemaFields.Where(field =>
            string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase)))
        {
            return field.Type switch
            {
                MetadataV2FieldType.Date => TemporalPropertyType.Date,
                _ => TemporalPropertyType.DateTime,
            };
        }
        return TemporalPropertyType.DateTime;
    }

}

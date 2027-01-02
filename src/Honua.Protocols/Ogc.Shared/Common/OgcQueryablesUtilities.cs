// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Globalization;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Common;

internal static partial class OgcQueryablesUtilities
{
    public static bool IsUnavailableSourceFailure(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && exception is not OutOfMemoryException
            and not OperationCanceledException
            and not TimeoutException
            && exception.InnerException is not TimeoutException
            && !IsMissingOrDriftedSource(exception);

    public static bool IsUnavailableCollectionSource(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && (HasInactiveConnection(exception) || IsMissingOrDriftedSource(exception));

    private static bool HasInactiveConnection(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DataConnectionInactiveException)
            {
                return true;
            }
        }

        return false;
    }

    // Let dropped tables/schemas and schema drift reach callers that omit broken collections
    // from listings while failing direct single-collection requests with 500/502.
    private static bool IsMissingOrDriftedSource(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SourceSchemaDriftException or DbException { SqlState: "42P01" or "3F000" })
            {
                return true;
            }
        }

        return false;
    }

    public readonly record struct TemporalExtentRead
    {
        public required MetadataV2Object Resource { get; init; }
        public required int LayerIndex { get; init; }
        public required IFeatureReader FeatureReader { get; init; }
        public ILogger? Logger { get; init; }
    }

    private static partial class Log
    {
        [LoggerMessage(
            Level = LogLevel.Warning,
            Message = "Failed to read temporal extent for layer {LayerIndex} field '{FieldName}'; omitting temporal extent.")]
        public static partial void TemporalExtentReadFailed(
            ILogger logger, int layerIndex, string fieldName, Exception exception);
    }
    public static bool IsSimpleQueryableField(MetadataV2Field field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.Type is MetadataV2FieldType.String
            or MetadataV2FieldType.Integer
            or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double
            or MetadataV2FieldType.Decimal
            or MetadataV2FieldType.Float
            or MetadataV2FieldType.Boolean
            or MetadataV2FieldType.DateTime
            or MetadataV2FieldType.TimestampOffset
            or MetadataV2FieldType.Date
            or MetadataV2FieldType.Time
            or MetadataV2FieldType.Uuid;
    }

    [RequiresPublishedLayerScope]
    public static async Task<TemporalExtent?> BuildTemporalExtentAsync(
        TemporalExtentRead request,
        CancellationToken cancellationToken)
    {
        var resource = request.Resource;
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(request.FeatureReader);

        // The range of a field the caller may not see is that field's values, so it is not reported.
        if (!TryResolveTemporalFieldsV2(resource, out var startName, out var startType, out var endName, out var endType)
            || resource.IsHiddenSchemaField(startName) || resource.IsHiddenSchemaField(endName))
        {
            return null;
        }

        var (startExtent, startFailed) = await TryReadTemporalBoundaryAsync(request, (startName!, startType), cancellationToken).ConfigureAwait(false);
        if (startFailed)
        {
            return null;
        }

        TemporalExtentResult? endExtent = null;
        if (!string.IsNullOrWhiteSpace(endName) &&
            !string.Equals(endName, startName, StringComparison.OrdinalIgnoreCase))
        {
            var (readEnd, endFailed) = await TryReadTemporalBoundaryAsync(request, (endName!, endType), cancellationToken).ConfigureAwait(false);
            if (endFailed)
            {
                return null;
            }

            endExtent = readEnd;
        }

        if (startExtent is null && endExtent is null)
        {
            return null;
        }

        return new TemporalExtent
        {
            Interval = ImmutableArray.Create(ImmutableArray.Create(
                FormatTemporalValue(startExtent?.Start),
                FormatTemporalValue(TemporalExtentResult.LatestOf(startExtent, endExtent))))
        };
    }

    [RequiresPublishedLayerScope]
    private static async Task<(TemporalExtentResult? Extent, bool Failed)> TryReadTemporalBoundaryAsync(
        TemporalExtentRead request,
        (string FieldName, TemporalPropertyType FieldType) field,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await request.FeatureReader.GetTemporalExtentAsync(
                request.LayerIndex, field.FieldName, field.FieldType, cancellationToken).ConfigureAwait(false), false);
        }
        catch (NotSupportedException)
        {
            return (null, true);
        }
        catch (Exception ex) when (IsUnavailableSourceFailure(ex, cancellationToken))
        {
            if (request.Logger is { } logger)
            {
                Log.TemporalExtentReadFailed(logger, request.LayerIndex, field.FieldName, ex);
            }

            return (null, true);
        }
    }

    public static bool TryResolveTemporalFieldsV2(
        MetadataV2Object resource,
        out string? startFieldName,
        out TemporalPropertyType startPropertyType,
        out string? endFieldName,
        out TemporalPropertyType endPropertyType)
    {
        ArgumentNullException.ThrowIfNull(resource);
        startFieldName = null;
        endFieldName = null;
        startPropertyType = TemporalPropertyType.DateTime;
        endPropertyType = TemporalPropertyType.DateTime;

        var fields = resource.ReadTemporalFields();
        if (string.IsNullOrWhiteSpace(fields.StartTimeField))
        {
            return false;
        }

        // The schema's spelling, not the configured one: attribute keys and storage columns are case-sensitive.
        if (!TryFindSchemaTemporalField(resource, fields.StartTimeField, out var start))
        {
            return false;
        }

        startFieldName = start.Name;
        startPropertyType = start.Type;

        if (string.IsNullOrWhiteSpace(fields.EndTimeField))
        {
            return true;
        }

        if (!TryFindSchemaTemporalField(resource, fields.EndTimeField, out var end))
        {
            // End field is configured but not in schema: fail the whole resolution.
            startFieldName = null;
            startPropertyType = TemporalPropertyType.DateTime;
            return false;
        }

        endFieldName = end.Name;
        endPropertyType = end.Type;
        return true;
    }

    private static bool TryFindSchemaTemporalField(
        MetadataV2Object resource,
        string fieldName,
        out (string Name, TemporalPropertyType Type) match)
    {
        foreach (var field in resource.SchemaFields)
        {
            if (!string.Equals(field.Name, fieldName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            switch (field.Type)
            {
                case MetadataV2FieldType.DateTime:
                case MetadataV2FieldType.TimestampOffset:
                    match = (field.Name, TemporalPropertyType.DateTime);
                    return true;
                case MetadataV2FieldType.Date:
                    match = (field.Name, TemporalPropertyType.Date);
                    return true;
            }
        }

        match = (fieldName, TemporalPropertyType.DateTime);
        return false;
    }

    private static string? FormatTemporalValue(DateTimeOffset? value)
    {
        if (!value.HasValue)
        {
            return null;
        }

        var utc = value.Value.ToUniversalTime();
        var format = utc.Ticks % TimeSpan.TicksPerSecond == 0
            ? "yyyy-MM-ddTHH:mm:ss'Z'"
            : "yyyy-MM-ddTHH:mm:ss.fffffff'Z'";
        return utc.ToString(format, CultureInfo.InvariantCulture);
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// The period a dataset's data covers, read from its time columns whenever its spatial extent is, so catalog
// records, ISO and DCAT describe and filter on that period. The time column is the dataset's declared start
// (and end) field, else the column the layer was published with for temporal history.
internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string TemporalColumnOption = "temporalColumn";
    private const string DataExceptionSqlStateClass = "22";

    private sealed record TimeColumn(string AttributeName, string StorageColumn);

    private sealed record LayerTimeColumns(TimeColumn Start, TimeColumn? End);

    private sealed record LayerTimeScan(LayerExtentRefreshMetadata Layer, LayerTimeColumns Columns);

    private sealed record LayerDataExtent(LayerExtentInsert? Spatial, MetadataV2TimeRange? Temporal);

    // The refreshed layers by storage id, scanned for their time spans in the transaction that refreshed them.
    private sealed record LayerTimeSource(NpgsqlTransaction Transaction, IReadOnlyDictionary<int, LayerExtentRefreshMetadata> Layers);

    private sealed record RefreshedResourceBinding(MetadataV2Object Resource, MetadataV2StorageBinding Binding, int StorageLayerId);

    private static MetadataV2ObjectTemporal? WithTimeSpan(MetadataV2ObjectTemporal? temporal, MetadataV2TimeRange? span)
    {
        var updated = (temporal ?? new MetadataV2ObjectTemporal()) with { Extent = span };
        return updated is { StartTimeField: null, EndTimeField: null, TrackIdField: null, Extent: null, AdditionalProperties: null or { Count: 0 } }
            ? null
            : updated;
    }

    // At publish the data's span replaces a requested one only when the data has times.
    private static MetadataV2ObjectTemporal? WithDataTimeSpan(MetadataV2ObjectTemporal? requested, MetadataV2TimeRange? span)
        => span is null ? requested : WithTimeSpan(requested, span);

    private static bool SameTimeSpan(MetadataV2TimeRange? stored, MetadataV2TimeRange? refreshed)
        => (stored?.Start, stored?.End).Equals((refreshed?.Start, refreshed?.End));

    // A layer the refresh did not scan, or a dataset with no time column, keeps the span it has.
    private async Task<MetadataV2TimeRange?> RefreshedTimeSpanAsync(
        LayerTimeSource? source,
        RefreshedResourceBinding target,
        CancellationToken cancellationToken)
    {
        var current = target.Resource.Temporal?.Extent;
        if (source is null || !source.Layers.TryGetValue(target.StorageLayerId, out var layer) ||
            TimeColumnsOf(target.Resource, target.Binding) is not { } columns)
        {
            return current;
        }

        return await ReadLayerTimeSpanAsync(source.Transaction, new LayerTimeScan(layer, columns), cancellationToken)
            .ConfigureAwait(false);
    }

    private static LayerTimeColumns? TimeColumnsForPublish(LayerPublishRequest request, IReadOnlyList<LayerFieldInsert> fields)
    {
        var declaredStart = Declared(request.Temporal?.StartTimeField);
        var start = PublishedTimeColumn(fields, declaredStart ?? Declared(request.TemporalColumn));
        if (start is null)
        {
            return null;
        }

        return new LayerTimeColumns(start, declaredStart is null ? null : PublishedTimeColumn(fields, Declared(request.Temporal?.EndTimeField)));
    }

    private static LayerTimeColumns? TimeColumnsOf(MetadataV2Object resource, MetadataV2StorageBinding binding)
    {
        var declared = resource.ReadTemporalFields();
        var declaredStart = Declared(declared.StartTimeField);
        var start = SchemaTimeColumn(resource, declaredStart ?? Declared(binding.ReadStringOption(TemporalColumnOption)));
        if (start is null)
        {
            return null;
        }

        return new LayerTimeColumns(start, declaredStart is null ? null : SchemaTimeColumn(resource, Declared(declared.EndTimeField)));
    }

    // A value that cannot be read as a time leaves the period unknown rather than failing the publish or refresh.
    private async Task<MetadataV2TimeRange?> ReadLayerTimeSpanAsync(
        NpgsqlTransaction transaction,
        LayerTimeScan scan,
        CancellationToken cancellationToken)
    {
        const string savepoint = "layer_time_span";
        await transaction.SaveAsync(savepoint, cancellationToken).ConfigureAwait(false);
        try
        {
            var span = await QueryLayerTimeSpanAsync(transaction, scan, cancellationToken).ConfigureAwait(false);
            await transaction.ReleaseAsync(savepoint, cancellationToken).ConfigureAwait(false);
            return span;
        }
        catch (PostgresException exception) when (exception.SqlState.StartsWith(DataExceptionSqlStateClass, StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(savepoint, cancellationToken).ConfigureAwait(false);
            Log.TimeSpanUnreadable(_logger, scan.Layer.LayerId, exception.SqlState);
            return null;
        }
    }

    private static async Task<MetadataV2TimeRange?> QueryLayerTimeSpanAsync(
        NpgsqlTransaction transaction,
        LayerTimeScan scan,
        CancellationToken cancellationToken)
    {
        var (layer, columns) = scan;
        var start = TimeExpression(layer, columns.Start, "@startAttribute");
        var end = columns.End is { } endColumn ? TimeExpression(layer, endColumn, "@endAttribute") : start;
        var layerPredicate = layer.IsManagedStore
            ? $" WHERE {SqlIdentifier.QuoteIdentifier(ManagedLayerDiscriminatorColumn)} = @layerId"
            : string.Empty;
        await using var command = new NpgsqlCommand(
            $"""
            SELECT MIN({start}), MAX({start}), MAX({end})
            FROM {SqlIdentifier.QuoteIdentifier(layer.Schema)}.{SqlIdentifier.QuoteIdentifier(layer.Table)}{layerPredicate}
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("@startAttribute", columns.Start.AttributeName);
        command.Parameters.AddWithValue("@endAttribute", columns.End?.AttributeName ?? columns.Start.AttributeName);
        command.Parameters.AddWithValue("@layerId", layer.LayerId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var earliest = ReadInstant(reader, 0);
        var latest = Later(ReadInstant(reader, 1), ReadInstant(reader, 2));
        return earliest is null && latest is null ? null : new MetadataV2TimeRange { Start = earliest, End = latest };
    }

    // Managed rows keep attributes as JSON text, ISO-8601 or epoch milliseconds; source tables keep typed columns.
    private static string TimeExpression(LayerExtentRefreshMetadata layer, TimeColumn column, string attributeParameter)
        => layer.IsManagedStore
            ? FeatureQueryBuilder.BuildEpochAwareOrderByCast($"{DatabaseSchema.AttributesColumn} ->> {attributeParameter}", "timestamptz")
            : SqlIdentifier.QuoteIdentifier(column.StorageColumn);

    // A row without an end time is an instant at its start, so the period ends at the latest of either.
    private static DateTimeOffset? Later(DateTimeOffset? latestStart, DateTimeOffset? latestEnd)
        => latestStart is null || latestEnd is null ? latestStart ?? latestEnd : latestStart > latestEnd ? latestStart : latestEnd;

    // A time column without a zone holds UTC, as the feature readers serve it.
    private static DateTimeOffset? ReadInstant(NpgsqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : reader.GetValue(ordinal) switch
            {
                DateTime { Kind: DateTimeKind.Utc } utc => new DateTimeOffset(utc),
                DateTime unzoned => new DateTimeOffset(DateTime.SpecifyKind(unzoned, DateTimeKind.Utc)),
                DateOnly date => new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                DateTimeOffset instant => instant.ToUniversalTime(),
                _ => null,
            };

    private static TimeColumn? PublishedTimeColumn(IReadOnlyList<LayerFieldInsert> fields, string? name)
        => name is not null && fields.FirstOrDefault(field => field.Publishes(name)) is { } field && IsTimeType(field.Type)
            ? new TimeColumn(field.Name, field.SourceColumn ?? field.Name)
            : null;

    // A field hidden from callers keeps its values out of the public description too.
    private static TimeColumn? SchemaTimeColumn(MetadataV2Object resource, string? name)
        => name is not null && !resource.IsHiddenSchemaField(name) &&
           resource.SchemaFields.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase)) is { } field &&
           IsTimeType(field.Type)
            ? new TimeColumn(field.Name, field.SourceColumn ?? field.Name)
            : null;

    private static bool IsTimeType(MetadataV2FieldType type)
        => type is MetadataV2FieldType.Date or MetadataV2FieldType.DateTime or MetadataV2FieldType.TimestampOffset;

    private static string? Declared(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 8209,
            Level = LogLevel.Warning,
            Message = "Layer {LayerId} time span was left unknown: a time value could not be read (SQLSTATE {SqlState})")]
        public static partial void TimeSpanUnreadable(ILogger logger, int layerId, string sqlState);
    }
}

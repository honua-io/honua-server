// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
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

    internal sealed record TimeColumn(string AttributeName, string StorageColumn);

    internal sealed record LayerTimeColumns(TimeColumn Start, TimeColumn? End);

    internal sealed record LayerTimeScan(LayerExtentRefreshMetadata Layer, LayerTimeColumns Columns);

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
        if (TimeFieldHidden(target.Resource, target.Binding))
        {
            return null;
        }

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

        return new LayerTimeColumns(start, PublishedTimeColumn(fields, Declared(request.Temporal?.EndTimeField)));
    }

    private static LayerTimeColumns? TimeColumnsOf(MetadataV2Object resource, MetadataV2StorageBinding binding)
    {
        var start = SchemaTimeColumn(resource, StartTimeFieldOf(resource, binding));
        return start is null ? null : new LayerTimeColumns(start, SchemaTimeColumn(resource, Declared(resource.ReadTemporalFields().EndTimeField)));
    }

    private static string? StartTimeFieldOf(MetadataV2Object resource, MetadataV2StorageBinding binding)
        => Declared(resource.ReadTemporalFields().StartTimeField) ?? Declared(binding.ReadStringOption(TemporalColumnOption));

    // A span read from a hidden field is withdrawn with the field.
    private static bool TimeFieldHidden(MetadataV2Object resource, MetadataV2StorageBinding binding)
        => resource.IsHiddenSchemaField(StartTimeFieldOf(resource, binding)) ||
           resource.IsHiddenSchemaField(Declared(resource.ReadTemporalFields().EndTimeField));

    // A value that cannot be read as a time, or a declared time field the table lacks or does not store as a time,
    // leaves the period unknown rather than failing the publish or refresh.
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
        catch (Exception exception) when (IsUnreadableTime(exception))
        {
            await transaction.RollbackAsync(savepoint, cancellationToken).ConfigureAwait(false);
            await transaction.ReleaseAsync(savepoint, cancellationToken).ConfigureAwait(false);
            Log.TimeSpanUnreadable(_logger, scan.Layer.LayerId, exception.GetType().Name);
            return null;
        }
    }

    // A server-side data exception, or a value outside the range .NET dates can hold.
    private static bool IsUnreadableTime(Exception exception)
        => exception is InvalidCastException or ArgumentOutOfRangeException or OverflowException ||
           (exception is PostgresException postgres &&
            (postgres.SqlState.StartsWith(DataExceptionSqlStateClass, StringComparison.Ordinal) ||
             postgres.SqlState is PostgresErrorCodes.UndefinedColumn or PostgresErrorCodes.UndefinedFunction or PostgresErrorCodes.DatatypeMismatch));

    private static async Task<MetadataV2TimeRange?> QueryLayerTimeSpanAsync(
        NpgsqlTransaction transaction,
        LayerTimeScan scan,
        CancellationToken cancellationToken)
    {
        await using var command = CreateLayerTimeSpanCommand(transaction, scan);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var earliest = ReadInstant(reader, 0);
        var latest = Later(ReadInstant(reader, 1), ReadInstant(reader, 2));
        return earliest is null && latest is null ? null : new MetadataV2TimeRange { Start = earliest, End = latest };
    }

    internal static NpgsqlCommand CreateLayerTimeSpanCommand(NpgsqlTransaction? transaction, LayerTimeScan scan)
    {
        var (layer, columns) = scan;
        var start = TimeExpression(layer, columns.Start, "@startAttribute");
        var end = columns.End is { } endColumn ? TimeExpression(layer, endColumn, "@endAttribute") : start;
        var layerPredicate = layer.IsManagedStore
            ? $" WHERE {SqlIdentifier.QuoteIdentifier(ManagedLayerDiscriminatorColumn)} = @layerId"
            : string.Empty;
        var command = new NpgsqlCommand(
            $"""
            SELECT MIN({start}) FILTER (WHERE isfinite({start})),
                   MAX({start}) FILTER (WHERE isfinite({start})),
                   MAX({end}) FILTER (WHERE isfinite({end}))
            FROM {SqlIdentifier.QuoteIdentifier(layer.Schema)}.{SqlIdentifier.QuoteIdentifier(layer.Table)}{layerPredicate}
            """,
            transaction?.Connection,
            transaction)
        {
            // Scan shares the extent timeout budget rather than the driver's 30-second default.
            CommandTimeout = LayerExtentCommandTimeoutSeconds
        };
        command.Parameters.AddWithValue("@startAttribute", columns.Start.AttributeName);
        command.Parameters.AddWithValue("@endAttribute", columns.End?.AttributeName ?? columns.Start.AttributeName);
        command.Parameters.AddWithValue("@layerId", layer.LayerId);
        return command;
    }

    // Managed rows keep attributes as JSON text: epoch milliseconds, or ISO-8601 that is UTC when no offset follows
    // its time of day (a date alone is UTC midnight), as a source column without a zone is. Source tables keep typed columns.
    private static string TimeExpression(LayerExtentRefreshMetadata layer, TimeColumn column, string attributeParameter)
    {
        if (!layer.IsManagedStore)
        {
            return SqlIdentifier.QuoteIdentifier(column.StorageColumn);
        }

        return ManagedTimeExpression($"NULLIF({DatabaseSchema.AttributesColumn} ->> {attributeParameter}, '')");
    }

    internal static string ManagedTimeExpression(string text)
        => $"(CASE WHEN {text} ~ '^-?[0-9]+$' THEN to_timestamp({text}::double precision / 1000.0) " +
           $"WHEN {text} ~ '[0-9]{{2}}:[0-9]{{2}}(:[0-9]{{2}}([.,][0-9]+)?)?(Z|z|[+-][0-9]{{2}}(:?[0-9]{{2}})?)$' THEN {text}::timestamptz " +
           $"ELSE {text}::timestamp AT TIME ZONE 'UTC' END)";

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
        => FindPublishedTemporalField(fields, name) is { } field ? new TimeColumn(field.Name, field.SourceColumn ?? field.Name) : null;

    // A field hidden from callers keeps its values out of the public description too.
    private static TimeColumn? SchemaTimeColumn(MetadataV2Object resource, string? name)
        => name is not null && !resource.IsHiddenSchemaField(name) &&
           resource.SchemaFields.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase)) is { } field &&
           IsPublishableTimeType(field.Type)
            ? new TimeColumn(field.Name, field.SourceColumn ?? field.Name)
            : null;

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

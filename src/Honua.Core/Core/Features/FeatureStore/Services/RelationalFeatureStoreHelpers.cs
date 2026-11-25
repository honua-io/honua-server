// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Core.Features.FeatureStore.Services;

internal static class RelationalFeatureStoreHelpers
{
    internal sealed class QueryOperation<TConnection, TCommand, TResult>
        where TConnection : DbConnection
        where TCommand : DbCommand
    {
        public required ActivitySource ActivitySource { get; init; }
        public required string ActivityName { get; init; }
        public string? DbSystem { get; init; }
        public required int LayerId { get; init; }
        public required Func<CancellationToken, Task<TConnection>> OpenConnection { get; init; }
        public required Func<TConnection, TCommand> CreateCommand { get; init; }
        public required Func<TCommand, CancellationToken, Task<TResult>> Execute { get; init; }
        public required Action<Exception> LogFailure { get; init; }
        public required Func<Exception, Exception> WrapException { get; init; }

        public Activity? StartActivity()
        {
            var activity = ActivitySource.StartActivity(ActivityName);
            if (DbSystem is not null)
            {
                activity?.SetTag("db.system", DbSystem);
            }

            activity?.SetTag("layer.id", LayerId);
            return activity;
        }
    }

    public static async Task<TResult> ExecuteQueryOperationAsync<TConnection, TCommand, TResult>(
        QueryOperation<TConnection, TCommand, TResult> operation,
        CancellationToken cancellationToken)
        where TConnection : DbConnection
        where TCommand : DbCommand
    {
        using var activity = operation.StartActivity();
        try
        {
            await using var connection = await operation.OpenConnection(cancellationToken).ConfigureAwait(false);
            await using var command = operation.CreateCommand(connection);
            var result = await operation.Execute(command, cancellationToken).ConfigureAwait(false);
            activity?.SetStatus(ActivityStatusCode.Ok);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            operation.LogFailure(ex);
            throw operation.WrapException(ex);
        }
    }

    public static async Task<long> ReadCountAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result is null or DBNull)
        {
            return 0L;
        }

        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    public static async Task<FeatureExtent?> ReadExtentAsync(
        DbCommand command,
        int srid,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
        {
            return null;
        }

        var minX = Convert.ToDouble(reader.GetValue(0), CultureInfo.InvariantCulture);
        var minY = Convert.ToDouble(reader.GetValue(1), CultureInfo.InvariantCulture);
        var maxX = Convert.ToDouble(reader.GetValue(2), CultureInfo.InvariantCulture);
        var maxY = Convert.ToDouble(reader.GetValue(3), CultureInfo.InvariantCulture);
        return FeatureExtent.Create(minX, minY, maxX, maxY, srid);
    }

    public static async Task<ImmutableArray<long>> ReadObjectIdsAsync(
        DbCommand command,
        CancellationToken cancellationToken)
    {
        var ids = ImmutableArray.CreateBuilder<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                ids.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
            }
        }

        return ids.ToImmutable();
    }

    public static async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ReadStatisticRowsAsync(
        DbCommand command,
        CancellationToken cancellationToken)
    {
        var rows = ImmutableArray.CreateBuilder<IReadOnlyDictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row.ToImmutable());
        }

        return rows.ToImmutable();
    }

    internal readonly record struct StatisticsOrderByFields(
        ImmutableArray<StatisticDefinition> Statistics,
        IReadOnlyList<string> GroupColumns,
        Func<string, string> QuoteAttribute);

    public static void AppendStatisticsOrderBy(
        StringBuilder sb,
        FeatureQuery query,
        StatisticsOrderByFields fields)
    {
        if (query.OrderBy is not { IsDefaultOrEmpty: false } orderBy)
        {
            return;
        }

        var terms = new List<string>(orderBy.Length);
        foreach (var clause in orderBy)
        {
            var expression = ResolveStatisticsOrderBy(clause.Field, fields);
            terms.Add($"{expression} {(clause.Ascending ? "ASC" : "DESC")}");
        }

        sb.Append(" ORDER BY ").Append(string.Join(", ", terms));
    }

    private static string ResolveStatisticsOrderBy(
        string field,
        StatisticsOrderByFields fields)
    {
        foreach (var stat in fields.Statistics)
        {
            if (stat.OutStatisticFieldName.Equals(field, StringComparison.OrdinalIgnoreCase))
            {
                return fields.QuoteAttribute(stat.OutStatisticFieldName);
            }
        }

        foreach (var groupField in fields.GroupColumns)
        {
            if (groupField.Equals(field, StringComparison.OrdinalIgnoreCase))
            {
                return fields.QuoteAttribute(groupField);
            }
        }

        throw new ArgumentException(
            $"Invalid statistics order-by field name: {field}. Aggregate ordering must name a declared statistic alias or group-by field.");
    }
}

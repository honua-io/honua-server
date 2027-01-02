// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    public async Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> ExecuteStatisticsQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = query.DisableJit && connection.Transaction is null
                ? await BeginJitFreeTransactionAsync(connection, cancellationToken).ConfigureAwait(false)
                : null;
            await using var command = CreateSafeCommand(connection, query.Sql);
            command.Transaction = transaction ?? connection.Transaction;

            command.Parameters.AddWithValue(layerId);
            foreach (var param in query.WhereParameters)
            {
                // Normalize like GetExtentAsync/GetMvtTileAsync: statistics/bins/H3
                // parameter lists can carry DateTimeOffset/DateTime values (date-bin
                // origins, CQL2 temporal literals) which Npgsql rejects for
                // timestamptz unless they are UTC.
                command.Parameters.AddWithValue(NormalizeParameterValue(param));
            }

            ApplyCommandTimeout(command, _queryTimeoutSeconds);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            var rows = new List<IReadOnlyDictionary<string, object?>>();
            var fieldCount = 0;
            string[]? fieldNames = null;

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (fieldNames == null)
                {
                    fieldCount = reader.FieldCount;
                    fieldNames = new string[fieldCount];
                    for (var i = 0; i < fieldCount; i++)
                    {
                        fieldNames[i] = reader.GetName(i);
                    }
                }

                var row = new Dictionary<string, object?>(fieldCount, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < fieldCount; i++)
                {
                    row[fieldNames[i]] = reader.IsDBNull(i)
                        ? null
                        : StatisticsValueConverter.Convert(reader.GetValue(i));
                }

                rows.Add(row);
            }

            if (transaction != null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
            }

            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("statistics", stopwatch.ElapsedMilliseconds, rows.Count);
            RecordPerformanceQuery("statistics", layerId, stopwatch.ElapsedMilliseconds, rows.Count);
            RecordSlowQuery("statistics", stopwatch.ElapsedMilliseconds, layerId, rows.Count);

            return rows.ToImmutableArray();
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("statistics_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    private static async Task<NpgsqlTransaction> BeginJitFreeTransactionAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var settings = connection.CreateCommand();
            settings.Transaction = transaction;
            settings.CommandText = "SET LOCAL jit = off";
            await settings.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

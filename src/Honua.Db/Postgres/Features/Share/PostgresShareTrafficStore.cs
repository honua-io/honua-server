// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Share.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Share;

internal sealed class PostgresShareTrafficStore : IShareTrafficStore
{
    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly string _trafficTable;

    public PostgresShareTrafficStore(IAdoNetDatabaseConnectionProvider connectionProvider, string? schemaName = null)
    {
        ArgumentNullException.ThrowIfNull(connectionProvider);
        _connectionProvider = connectionProvider;
        _trafficTable = SchemaSearchPath.QualifyTable("share_traffic_buckets", schemaName);
    }

    public Task<ShareTrafficSummary> GetSummaryAsync(
        ShareTrafficQuery query,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(query);
            var periodStart = TruncateToPostgresMicrosecondUtc(query.PeriodStart);
            var periodEnd = TruncateToPostgresMicrosecondUtc(query.PeriodEnd);

            var sql = $"""
                SELECT COALESCE(SUM(public_count), 0)::bigint,
                       COALESCE(SUM(public_link_count), 0)::bigint,
                       COALESCE(SUM(embed_count), 0)::bigint,
                       COALESCE(SUM(open_data_count), 0)::bigint,
                       COALESCE(SUM(dcat_count), 0)::bigint,
                       COALESCE(SUM(stac_count), 0)::bigint,
                       COALESCE(SUM(export_count), 0)::bigint
                FROM {_trafficTable}
                WHERE bucket_start >= @period_start
                  AND bucket_start < @period_end
                  AND (@service_name IS NULL OR service_name = @service_name)
                  AND (@layer_id IS NULL OR layer_id = @layer_id)
                  AND (@resource_id IS NULL OR resource_id = @resource_id)
                """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection.Connection);
            AddTrafficParameters(command, query, periodStart, periodEnd);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var counts = await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                ? ReadCounts(reader, 0)
                : new ShareTrafficCounts();

            return new ShareTrafficSummary
            {
                ItemRef = query.ItemRef,
                PeriodStart = query.PeriodStart,
                PeriodEnd = query.PeriodEnd,
                ByInteractionType = counts,
                TotalRequests = Total(counts)
            };
        });

    public Task<ShareTrafficSeries> GetSeriesAsync(
        ShareTrafficQuery query,
        CancellationToken cancellationToken = default)
        => TranslateStoreFailuresAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(query);
            var periodStart = TruncateToPostgresMicrosecondUtc(query.PeriodStart);
            var periodEnd = TruncateToPostgresMicrosecondUtc(query.PeriodEnd);

            var sql = $"""
                SELECT date_bin(@bucket_duration, bucket_start, @period_start) AS bucket_start,
                       COALESCE(SUM(public_count), 0)::bigint,
                       COALESCE(SUM(public_link_count), 0)::bigint,
                       COALESCE(SUM(embed_count), 0)::bigint,
                       COALESCE(SUM(open_data_count), 0)::bigint,
                       COALESCE(SUM(dcat_count), 0)::bigint,
                       COALESCE(SUM(stac_count), 0)::bigint,
                       COALESCE(SUM(export_count), 0)::bigint
                FROM {_trafficTable}
                WHERE bucket_start >= @period_start
                  AND bucket_start < @period_end
                  AND (@service_name IS NULL OR service_name = @service_name)
                  AND (@layer_id IS NULL OR layer_id = @layer_id)
                  AND (@resource_id IS NULL OR resource_id = @resource_id)
                GROUP BY 1
                ORDER BY 1
                """;

            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var command = new NpgsqlCommand(sql, connection.Connection);
            AddTrafficParameters(command, query, periodStart, periodEnd);
            command.Parameters.Add(new NpgsqlParameter("@bucket_duration", NpgsqlDbType.Interval) { Value = query.BucketDuration });

            var countsByBucket = new Dictionary<DateTimeOffset, ShareTrafficCounts>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var bucketStart = TruncateToPostgresMicrosecondUtc(reader.GetFieldValue<DateTimeOffset>(0));
                countsByBucket[bucketStart] = ReadCounts(reader, 1);
            }

            var buckets = new List<ShareTrafficBucket>();
            for (var cursor = periodStart; cursor < periodEnd; cursor = cursor.Add(query.BucketDuration))
            {
                var counts = countsByBucket.GetValueOrDefault(cursor) ?? new ShareTrafficCounts();
                buckets.Add(new ShareTrafficBucket
                {
                    BucketStart = cursor,
                    ByInteractionType = counts,
                    Total = Total(counts)
                });
            }

            return new ShareTrafficSeries
            {
                ItemRef = query.ItemRef,
                PeriodStart = periodStart,
                PeriodEnd = periodEnd,
                BucketDuration = query.BucketDuration,
                Buckets = buckets
            };
        });

    internal static DateTimeOffset TruncateToPostgresMicrosecondUtc(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        var truncatedTicks = utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMicrosecond);
        return new DateTimeOffset(truncatedTicks, TimeSpan.Zero);
    }

    private static void AddTrafficParameters(
        NpgsqlCommand command,
        ShareTrafficQuery query,
        DateTimeOffset periodStart,
        DateTimeOffset periodEnd)
    {
        command.Parameters.AddWithValue("@period_start", periodStart);
        command.Parameters.AddWithValue("@period_end", periodEnd);
        command.Parameters.Add(new NpgsqlParameter("@service_name", NpgsqlDbType.Text)
        {
            Value = (object?)query.ItemRef?.ServiceName ?? DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("@layer_id", NpgsqlDbType.Integer)
        {
            Value = query.ItemRef is { } itemRef ? itemRef.LayerId : DBNull.Value
        });
        command.Parameters.Add(new NpgsqlParameter("@resource_id", NpgsqlDbType.Text)
        {
            Value = (object?)query.ItemRef?.ResourceId ?? DBNull.Value
        });
    }

    private static ShareTrafficCounts ReadCounts(NpgsqlDataReader reader, int offset)
        => new()
        {
            Public = reader.GetInt64(offset),
            PublicLink = reader.GetInt64(offset + 1),
            Embed = reader.GetInt64(offset + 2),
            OpenData = reader.GetInt64(offset + 3),
            Dcat = reader.GetInt64(offset + 4),
            Stac = reader.GetInt64(offset + 5),
            Export = reader.GetInt64(offset + 6)
        };

    private static long Total(ShareTrafficCounts counts)
        => counts.Public
            + counts.PublicLink
            + counts.Embed
            + counts.OpenData
            + counts.Dcat
            + counts.Stac
            + counts.Export;

    private static async Task<T> TranslateStoreFailuresAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (ShareTrafficStoreUnavailableException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ServiceUnavailableException ex)
        {
            throw new ShareTrafficStoreUnavailableException("Share traffic store is unavailable.", ex);
        }
        catch (NpgsqlException ex) when (PostgresShareStoreHelpers.IsStoreUnavailable(ex))
        {
            throw new ShareTrafficStoreUnavailableException("Share traffic store is unavailable.", ex);
        }
        catch (TimeoutException ex)
        {
            throw new ShareTrafficStoreUnavailableException("Share traffic store is unavailable.", ex);
        }
    }
}

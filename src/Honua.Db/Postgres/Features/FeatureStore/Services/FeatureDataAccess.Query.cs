// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Npgsql;
using CoreParameterizedQuery = Honua.Core.Features.FeatureStore.Domain.ParameterizedQuery;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    public async Task<long> ExecuteCountQueryAsync(CoreParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            var readRequest = WithOperation(
                CreateReadRequest(connection, query.Sql, cmd => AddQueryParameters(cmd, featureQuery, layerId, query.WhereParameters)),
                "count");

            var result = await ExecuteScalarWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
            var count = Convert.ToInt64(result, CultureInfo.InvariantCulture);

            stopwatch.Stop();
            var recordCount = count > int.MaxValue ? int.MaxValue : (int)count;
            _cacheManager.RecordQueryMetrics("count", stopwatch.ElapsedMilliseconds, recordCount);
            RecordPerformanceQuery("count", layerId, stopwatch.ElapsedMilliseconds, recordCount);
            LogSlowQuery("count", stopwatch.ElapsedMilliseconds, layerId, count <= int.MaxValue ? (int?)count : null);

            return count;
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("count_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    private static int ResolveBuilderCapacity(FeatureQuery featureQuery)
        => featureQuery.Limit is > 0 and < int.MaxValue
            ? Math.Min(featureQuery.Limit.Value, 1024)
            : 256;

    public async Task<ImmutableArray<Feature>> ExecuteSelectQueryAsync(CoreParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
    {
        var (items, _) = await ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<Feature>
            {
                Request = new SelectQueryRequest { Query = query, FeatureQuery = featureQuery, LayerId = layerId },
                MetricName = "select",
                TotalCountMode = TotalCountProjectionMode.IncludeAttribute,
                ReadRow = ReadFeature
            },
            cancellationToken).ConfigureAwait(false);
        return items;
    }

    public async Task<ImmutableArray<ProjectedPoint>> ExecuteSelectProjectedPointsAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            var readRequest = WithOperation(
                CreateSequentialReadRequest(connection, query.Sql, cmd => AddQueryParameters(cmd, featureQuery, layerId, query.WhereParameters)),
                "select_points");

            var points = ImmutableArray.CreateBuilder<ProjectedPoint>(ResolveBuilderCapacity(featureQuery));
            await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
            var reader = ownedReader.Reader;

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (reader.IsDBNull(0))
                {
                    continue;
                }

                var x = reader.GetDouble(0);
                if (reader.IsDBNull(1))
                {
                    continue;
                }

                var y = reader.GetDouble(1);
                var featureCount = 1;
                if (reader.FieldCount > 2 && !reader.IsDBNull(2))
                {
                    var rawCount = reader.GetInt64(2);
                    featureCount = rawCount > int.MaxValue ? int.MaxValue : (int)Math.Max(1, rawCount);
                }

                points.Add(new ProjectedPoint(x, y, featureCount));
            }

            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_points", stopwatch.ElapsedMilliseconds, points.Count);
            RecordPerformanceQuery("select_points", layerId, stopwatch.ElapsedMilliseconds, points.Count);
            LogSlowQuery("select_points", stopwatch.ElapsedMilliseconds, layerId, points.Count);

            return points.DrainToImmutable();
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_points_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<ImmutableArray<RawGeoServicesFeature>> ExecuteSelectRawGeoServicesPointQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            var readRequest = WithOperation(
                CreateSequentialReadRequest(connection, query.Sql, cmd => AddQueryParameters(cmd, featureQuery, layerId, query.WhereParameters)),
                "select_raw_geoservices");

            var features = ImmutableArray.CreateBuilder<RawGeoServicesFeature>(ResolveBuilderCapacity(featureQuery));
            await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
            var reader = ownedReader.Reader;

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                features.Add(ReadRawGeoServicesFeature(reader));
            }

            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_raw_geoservices", stopwatch.ElapsedMilliseconds, features.Count);
            RecordPerformanceQuery("select_raw_geoservices", layerId, stopwatch.ElapsedMilliseconds, features.Count);
            LogSlowQuery("select_raw_geoservices", stopwatch.ElapsedMilliseconds, layerId, features.Count);

            return features.DrainToImmutable();
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_raw_geoservices_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<ImmutableArray<GmlFeature>> ExecuteSelectGmlQueryAsync(CoreParameterizedQuery query, FeatureQuery featureQuery, int layerId, CancellationToken cancellationToken)
    {
        var (items, _) = await ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<GmlFeature>
            {
                Request = new SelectQueryRequest { Query = query, FeatureQuery = featureQuery, LayerId = layerId },
                MetricName = "select_gml",
                TotalCountMode = TotalCountProjectionMode.IncludeAttribute,
                ReadRow = ReadGmlFeature
            },
            cancellationToken).ConfigureAwait(false);
        return items;
    }

    public async Task<ImmutableArray<EncodedGeoJsonFeature>> ExecuteSelectGeoJsonQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var (items, _) = await ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<EncodedGeoJsonFeature>
            {
                Request = new SelectQueryRequest { Query = query, FeatureQuery = featureQuery, LayerId = layerId },
                MetricName = "select_geojson",
                TotalCountMode = TotalCountProjectionMode.IncludeAttribute,
                ReadRow = ReadGeoJsonFeature
            },
            cancellationToken).ConfigureAwait(false);
        return items;
    }

    public async Task<ImmutableArray<RawGeoJsonFeature>> ExecuteSelectRawGeoJsonQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            var readRequest = WithOperation(
                CreateSequentialReadRequest(connection, query.Sql, cmd => AddQueryParameters(cmd, featureQuery, layerId, query.WhereParameters)),
                "select_raw_geojson");

            var rowsRequest = new RawGeoJsonReadRequest
            {
                ReadRequest = readRequest,
                Capacity = ResolveBuilderCapacity(featureQuery),
                UseCustomPagePlan = connection.Transaction is null && ShouldUseCustomPagePlan(featureQuery),
            };
            var features = await ReadRawGeoJsonRowsAsync(rowsRequest, cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_raw_geojson", stopwatch.ElapsedMilliseconds, features.Length);
            RecordPerformanceQuery("select_raw_geojson", layerId, stopwatch.ElapsedMilliseconds, features.Length);
            LogSlowQuery("select_raw_geojson", stopwatch.ElapsedMilliseconds, layerId, features.Length);

            return features;
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_raw_geojson_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    private sealed class RawGeoJsonReadRequest
    {
        public required Honua.Db.Postgres.Features.Infrastructure.Caching.CachedPlanReadRequest ReadRequest { get; init; }
        public required int Capacity { get; init; }
        public required bool UseCustomPagePlan { get; init; }
    }

    private async Task<ImmutableArray<RawGeoJsonFeature>> ReadRawGeoJsonRowsAsync(
        RawGeoJsonReadRequest request,
        CancellationToken cancellationToken)
    {
        var features = ImmutableArray.CreateBuilder<RawGeoJsonFeature>(request.Capacity);
        if (request.UseCustomPagePlan)
        {
            var (batch, batchReader) = await ExecuteCustomPageReaderAsync(request.ReadRequest, cancellationToken).ConfigureAwait(false);
            await using (batch)
            await using (batchReader)
            {
                while (await batchReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    features.Add(ReadRawGeoJsonFeature(batchReader));
                }
            }

            return features.DrainToImmutable();
        }

        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(request.ReadRequest, cancellationToken).ConfigureAwait(false);
        while (await ownedReader.Reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            features.Add(ReadRawGeoJsonFeature(ownedReader.Reader));
        }

        return features.DrainToImmutable();
    }

    public async Task<ImmutableArray<KmlFeature>> ExecuteSelectKmlQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var (items, _) = await ExecuteSelectWithTotalCountAsync(
            new SelectExecutionPlan<KmlFeature>
            {
                Request = new SelectQueryRequest { Query = query, FeatureQuery = featureQuery, LayerId = layerId },
                MetricName = "select_kml",
                TotalCountMode = TotalCountProjectionMode.IncludeAttribute,
                ReadRow = ReadKmlFeature
            },
            cancellationToken).ConfigureAwait(false);
        return items;
    }

    public async Task<byte[]?> ExecuteSelectFlatGeobufQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            var readRequest = WithOperation(
                CreateReadRequest(connection, query.Sql, cmd => AddQueryParameters(cmd, featureQuery, layerId, query.WhereParameters)),
                "select_fgb");

            await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
            var reader = ownedReader.Reader;
            if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0))
            {
                stopwatch.Stop();
                _cacheManager.RecordQueryMetrics("select_fgb", stopwatch.ElapsedMilliseconds, 0);
                RecordPerformanceQuery("select_fgb", layerId, stopwatch.ElapsedMilliseconds, 0);
                LogSlowQuery("select_fgb", stopwatch.ElapsedMilliseconds, layerId, 0);
                return null;
            }

            var payload = reader.GetFieldValue<byte[]>(0);

            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_fgb", stopwatch.ElapsedMilliseconds, payload.Length > 0 ? 1 : 0);
            RecordPerformanceQuery("select_fgb", layerId, stopwatch.ElapsedMilliseconds, payload.Length > 0 ? 1 : 0);
            LogSlowQuery("select_fgb", stopwatch.ElapsedMilliseconds, layerId, payload.Length > 0 ? 1 : 0);

            return payload;
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_fgb_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<byte[]?> ExecuteSelectGeobufQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            var readRequest = WithOperation(
                CreateReadRequest(connection, query.Sql, cmd => AddQueryParameters(cmd, featureQuery, layerId, query.WhereParameters)),
                "select_geobuf");

            await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
            var reader = ownedReader.Reader;
            if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0))
            {
                stopwatch.Stop();
                _cacheManager.RecordQueryMetrics("select_geobuf", stopwatch.ElapsedMilliseconds, 0);
                RecordPerformanceQuery("select_geobuf", layerId, stopwatch.ElapsedMilliseconds, 0);
                LogSlowQuery("select_geobuf", stopwatch.ElapsedMilliseconds, layerId, 0);
                return null;
            }

            var payload = reader.GetFieldValue<byte[]>(0);

            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_geobuf", stopwatch.ElapsedMilliseconds, payload.Length > 0 ? 1 : 0);
            RecordPerformanceQuery("select_geobuf", layerId, stopwatch.ElapsedMilliseconds, payload.Length > 0 ? 1 : 0);
            LogSlowQuery("select_geobuf", stopwatch.ElapsedMilliseconds, layerId, payload.Length > 0 ? 1 : 0);

            return payload;
        }
        catch (Exception)
        {
            stopwatch.Stop();
            _cacheManager.RecordQueryMetrics("select_geobuf_error", stopwatch.ElapsedMilliseconds);
            throw;
        }
    }

    public async Task<ImmutableArray<long>> ExecuteSelectObjectIdsQueryAsync(
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        int layerId,
        CancellationToken cancellationToken)
    {
        var objectIds = await StreamSelectObjectIdsQueryAsync(new ObjectIdQueryRequest(query, featureQuery, layerId), cancellationToken).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        return [.. objectIds];
    }

    public async Task<Feature?> GetFeatureAsync(int layerId, long featureId, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var geometrySelect = _geometryProcessor.GetGeometrySelectExpression(geometryStorageType, new FeatureQuery());

        var sql = $@"
            SELECT objectid, {geometrySelect}, attributes
            FROM {_tableName}
            WHERE layer_id = $1 AND objectid = $2";

        var readRequest = WithOperation(
            CreateReadRequest(connection, sql, cmd =>
            {
                cmd.Parameters.AddWithValue(layerId);
                cmd.Parameters.AddWithValue(featureId);
            }),
            "get_feature");

        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadFeature(reader);
    }

    public async Task<FeatureExtent?> GetExtentAsync(
        int layerId,
        CoreParameterizedQuery? query,
        FeatureQuery featureQuery,
        CancellationToken cancellationToken)
    {
        if (query == null)
        {
            return null;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = WithOperation(
            CreateReadRequest(connection, query.Sql, BindLayerWhereParameters(layerId, query.WhereParameters)),
            "get_extent");

        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;

        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0))
        {
            return null;
        }

        var minx = reader.GetDouble(0);
        var miny = reader.GetDouble(1);
        var maxx = reader.GetDouble(2);
        var maxy = reader.GetDouble(3);

        // ST_Extent returns a box without CRS metadata. Read the actual CRS of the
        // same nonempty, filtered and optionally transformed rows, never a caller
        // hint or a WGS84 default that could relabel projected coordinates.
        if (reader.IsDBNull(4) || reader.IsDBNull(5))
        {
            throw new InvalidOperationException("The feature extent has no observed coordinate reference system.");
        }
        var spatialReference = reader.GetInt32(4);
        if (spatialReference <= 0 || spatialReference != reader.GetInt32(5))
        {
            throw new InvalidOperationException("The feature extent requires one known coordinate reference system.");
        }

        return FeatureExtent.Create(minx, miny, maxx, maxy, spatialReference);
    }

    public async Task<TemporalExtentResult?> GetTemporalExtentAsync(
        int layerId,
        CoreParameterizedQuery? query,
        CancellationToken cancellationToken)
    {
        if (query == null)
        {
            return null;
        }

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = WithOperation(
            CreateReadRequest(connection, query.Sql, BindLayerWhereParameters(layerId, query.WhereParameters)),
            "get_temporal_extent");

        await using var ownedReader = await ExecuteReaderWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        var reader = ownedReader.Reader;

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var start = ReadTemporalValue(reader, 0);
        var end = ReadTemporalValue(reader, 1);

        if (start == null && end == null)
        {
            return null;
        }

        return TemporalExtentResult.Create(start, end);
    }

    public async Task<byte[]?> GetMvtTileAsync(int layerId, CoreParameterizedQuery query, long maxTileSize, CancellationToken cancellationToken)
    {
        using var pooled = await GetMvtTilePooledAsync(query, maxTileSize, cancellationToken).ConfigureAwait(false);
        return pooled is null ? null : pooled.Span.ToArray();
    }

    internal async Task<Honua.Core.Features.Tiles.PooledTileData?> GetMvtTilePooledAsync(
        CoreParameterizedQuery query, long maxTileSize, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = CreateReadRequest(
            connection,
            query.Sql,
            cmd =>
            {
                foreach (var param in query.WhereParameters)
                {
                    cmd.Parameters.AddWithValue(NormalizeParameterValue(param));
                }
            }) with
        {
            CommandTimeoutSeconds = _tileTimeoutSeconds,
            Behavior = CommandBehavior.SequentialAccess,
            Operation = "mvt_tile"
        };

        return await PostgresMvtReader.ReadPooledWithPlanHealAsync(
            readRequest,
            new MvtTileHealReadOptions(_planHealContext, maxTileSize),
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<long> CountMvtTilePointsAsync(CoreParameterizedQuery query, CancellationToken cancellationToken)
    {
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        var readRequest = CreateReadRequest(
            connection,
            query.Sql,
            cmd =>
            {
                foreach (var param in query.WhereParameters)
                {
                    cmd.Parameters.AddWithValue(NormalizeParameterValue(param));
                }
            }) with
        {
            CommandTimeoutSeconds = _tileTimeoutSeconds,
            Operation = "mvt_point_density"
        };

        var result = await ExecuteScalarWithPlanHealAsync(readRequest, cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    internal static DateTimeOffset? ReadTemporalValue(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var value = reader.GetValue(ordinal);
        return value switch
        {
            DateTimeOffset dto => dto,
            DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(
                dateTime,
                dateTime.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dateTime.Kind)),
            DateOnly dateOnly => new DateTimeOffset(dateOnly.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
            string text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) => parsed,
            _ => null
        };
    }

    public IAsyncEnumerable<Feature> StreamFeaturesAsync(
        int layerId,
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        CancellationToken cancellationToken)
        => StreamRowsAsync(
            new SelectQueryRequest { LayerId = layerId, Query = query, FeatureQuery = featureQuery },
            ReadFeature,
            cancellationToken);

    public IAsyncEnumerable<GmlFeature> StreamGmlFeaturesAsync(
        int layerId,
        CoreParameterizedQuery query,
        FeatureQuery featureQuery,
        CancellationToken cancellationToken)
        => StreamRowsAsync(
            new SelectQueryRequest { LayerId = layerId, Query = query, FeatureQuery = featureQuery },
            ReadGmlFeature,
            cancellationToken);
}

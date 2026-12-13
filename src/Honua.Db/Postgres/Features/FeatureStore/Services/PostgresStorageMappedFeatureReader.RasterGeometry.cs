// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader : IRasterGeometryReader
{
    public async IAsyncEnumerable<ImmutableArray<Feature>> StreamRasterGeometryBatchesAsync(
        FeatureQuery query,
        int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        if (!query.ExcludeAttributes || query.Distinct || query.IncludeReadStateToken || query.SpatialFilter is { ReturnDistance: true })
        {
            throw new NotSupportedException("Raster geometry batches require a geometry-only feature query.");
        }

        query = await ApplyReadSecurityAsync(query, cancellationToken).ConfigureAwait(false);
        ImmutableArray<Feature> batch;
        await using (var budget = await OpenBudgetedConnectionAsync(query, cancellationToken).ConfigureAwait(false))
        {
            var options = new FeatureReadOpenOptions(FeatureReadPagingMode.Exact, FeatureReadPlanMode.Default, budget?.Lease)
            {
                Projection = FeatureSelectProjection.RasterGeometry
            };
            await using var session = await OpenFeatureReadSessionAsync(query, options, cancellationToken).ConfigureAwait(false);
            while (true)
            {
                batch = await ReadRasterGeometryBatchAsync(session.Reader!, batchSize, cancellationToken).ConfigureAwait(false);
                if (batch.Length < batchSize)
                {
                    break;
                }
                yield return batch;
            }

            await session.DisposeQueryAsync().ConfigureAwait(false);
            if (budget is not null)
            {
                await budget.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // A short page has exhausted the reader. Release its connection slot before drawing it.
        if (!batch.IsEmpty)
        {
            yield return batch;
        }
    }

    private string BuildSelectedGeometryExpression(FeatureQuery query, FeatureSelectProjection projection)
    {
        var fallback = BuildGeometryExpression(query);
        var outputSrid = query.OutputSrid ?? _advertisedSrid;
        if (projection != FeatureSelectProjection.RasterGeometry || !CanProjectRasterPointsDirectly(query, outputSrid))
        {
            return fallback;
        }

        // Exact intersection with this envelope proves a 2D point is finite and needs no clamp.
        // Mixed sources can still contain shapes extending outside it or invalid Z/M ordinates.
        var column = $"{_geometryColumn}::geometry";
        return $"CASE WHEN {IsOrdinaryRasterPoint(column)} THEN ST_Transform({column}, {outputSrid}) ELSE {fallback} END";
    }

    private string IsOrdinaryRasterPoint(string column) =>
        $"ST_GeometryType({column}) = 'ST_Point' AND ST_Zmflag({column}) = 0 AND ST_SRID({column}) = {_storageSrid}";

    private string BuildRasterPointColumns(FeatureQuery query, string geometrySelect)
    {
        if (query.ExcludeGeometry || _geometryColumn is null || _storageSrid != 4326 ||
            (query.OutputSrid ?? _advertisedSrid) != 3857 || !CanProjectRasterPointsDirectly(query, 3857))
        {
            return $"{geometrySelect} AS geometry, NULL::pg_catalog.point AS __honua_wgs84_point";
        }

        // Preserve the normal encoded geometry for mixed rows. Only XY points in the exact
        // viewport can bypass PostGIS projection and be sent as a native pair of doubles.
        var column = $"{_geometryColumn}::geometry";
        var direct = IsOrdinaryRasterPoint(column);
        return $"CASE WHEN {direct} THEN NULL ELSE {geometrySelect} END AS geometry, " +
               $"CASE WHEN {direct} THEN ({column})::pg_catalog.point END AS __honua_wgs84_point";
    }

    private bool CanProjectRasterPointsDirectly(FeatureQuery query, int outputSrid) =>
        query.OutputDatumTransformation is null &&
        SpatialReferenceExtensions.IsWebMercatorSrid(outputSrid) &&
        GeographicSridClassifier.IsGeographicSrid(_storageSrid) &&
        query.SpatialFilter is
        {
            EnvelopeMinX: >= -180,
            EnvelopeMaxX: <= 180,
            EnvelopeMinY: >= -SpatialConstants.WebMercatorMaxLatitude,
            EnvelopeMaxY: <= SpatialConstants.WebMercatorMaxLatitude
        } filter &&
        filter.EnvelopeMinX < filter.EnvelopeMaxX && filter.EnvelopeMinY < filter.EnvelopeMaxY &&
        IsNativePointEnvelope(query, filter);

    private async Task<ImmutableArray<Feature>> ReadRasterGeometryBatchAsync(
        NpgsqlDataReader reader, int batchSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var rows = new PooledFeatureBuffer();
        while (rows.Count < batchSize && await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = ReadKey(reader);
            var geometry = reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1);
            rows.Add(Feature.Create(id, geometry));
        }

        return rows.ToImmutable(rows.Count);
    }
}

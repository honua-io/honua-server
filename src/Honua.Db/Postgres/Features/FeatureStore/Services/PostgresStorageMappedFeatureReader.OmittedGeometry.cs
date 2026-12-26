// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Shared.Models;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private readonly record struct GeometryBytesRead
    {
        public byte[]? Bytes { get; init; }

        public bool Omitted { get; init; }
    }

    private readonly record struct FeatureRowRead
    {
        public required Feature Feature { get; init; }

        public bool GeometryOmitted { get; init; }
    }

    private readonly record struct GeometryGuardChecks(Func<string, string> IsFinite)
    {
        public bool PointsOnly { get; init; }
    }

    private readonly record struct GeometryGuardParts(string Column, string Condition, string Expression);

    private string OmissionLayerId =>
        !string.IsNullOrWhiteSpace(_resource.Metadata.Id)
            ? _resource.Metadata.Id
            : !string.IsNullOrWhiteSpace(_resource.Metadata.Name)
                ? _resource.Metadata.Name
                : LayerName;

    private GeometryGuardParts? TryBuildGeometryGuardParts(FeatureQuery query, GeometryGuardChecks checks)
    {
        if (_geometryColumn == null)
        {
            return null;
        }

        var column = $"{_geometryColumn}::geometry";
        var outputSrid = query.OutputSrid ?? _advertisedSrid;
        var projectsGeographicStorage = GeographicSridClassifier.IsGeographicSrid(_storageSrid)
            && !GeographicSridClassifier.IsGeographicSrid(outputSrid)
            && !SpatialReferenceExtensions.IsWebMercatorSrid(outputSrid);
        var condition = checks.IsFinite(column);
        var projected = column;
        if (projectsGeographicStorage)
        {
            condition += " AND " + FiniteGeometrySql.IsNearGeographicRange(column);
            projected = checks.PointsOnly
                ? DatumTransformSql.TurnPointIntoLongitudeRange(column)
                : DatumTransformSql.TurnIntoLongitudeRange(column, _storageSrid);
        }

        // The Mercator clamp reads its input for each ordinate and shape. Guard the whole projection once.
        var geometryExpression = outputSrid == _storageSrid
            ? column
            : DatumTransformSql.BuildTransformExpression(projected, outputSrid, query.OutputDatumTransformation, _storageSrid);
        return new GeometryGuardParts(column, condition, geometryExpression);
    }

    private void ReportOmittedGeometries(long omittedGeometryCount, FeatureQuery query)
        => ReportOmittedGeometries(omittedGeometryCount, query.OutputSrid ?? _advertisedSrid);

    private void ReportOmittedGeometries(long omittedGeometryCount, int outputSrid)
        => FeatureGeometryOmissionMetrics.RecordOmitted(
            _logger,
            new GeometryOmissionReport(OmissionLayerId, omittedGeometryCount, outputSrid));

    private static GeometryBytesRead ReadGeometryBytes(NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return new GeometryBytesRead();
        }

        var bytes = reader.GetFieldValue<byte[]>(ordinal);
        return bytes.Length == 0
            ? new GeometryBytesRead { Omitted = true }
            : new GeometryBytesRead { Bytes = bytes };
    }

    private MappedFeatureRowContext CreateRowContext(FeatureReadSession session) => new()
    {
        NativeAttributes = session.NativeAttributes,
        AttributesReader = new FeatureAttributeReadContext(_jsonFields),
        DistanceOrdinal = ResolveDistanceOrdinal(session.Reader!, session.NativeAttributes),
        IsDistinctRow = session.ReadsDistinctRows,
        NumericDecimalFields = session.ReadsDecimalsAsNumbers ? _decimalFields : null
    };
}

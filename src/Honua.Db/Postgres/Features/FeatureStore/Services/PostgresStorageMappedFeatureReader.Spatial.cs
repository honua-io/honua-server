// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class PostgresStorageMappedFeatureReader
{
    private string BufferFilterGeometry(
        string filterGeometry,
        FeatureQuery query,
        SqlBuilder sql)
    {
        var filter = query.SpatialFilter!.Value;
        var distanceMeters = ConvertDistanceToMeters(filter.Distance!.Value, filter.DistanceUnit);
        var geographyFilter = ToWgs84Geography(filterGeometry, _storageSrid);
        var buffered = $"ST_Buffer({geographyFilter}, {sql.AddParameter(distanceMeters)})::geometry";
        return TransformFilterGeometryIfNeeded(
            buffered,
            new DatumTransformSql.FilterTransform(
                SpatialReference.WGS84.Wkid,
                _storageSrid,
                query.SpatialFilterDatumTransformation)
            {
                Relationship = filter.SpatialRelationship,
            });
    }

    private static string BuildRelationPredicate(
        (string GeometryColumn, string FilterGeometry) operands,
        SpatialFilter filter,
        SqlBuilder sql)
    {
        if (string.IsNullOrWhiteSpace(filter.RelationPattern))
        {
            throw new ArgumentException("relationParam is required for SpatialRelationship.Relation.");
        }

        var (geometryColumn, filterGeometry) = operands;
        var patternParam = sql.AddParameter(filter.RelationPattern);
        var predicate = $"ST_Relate({filterGeometry}, {geometryColumn}, {patternParam})";
        if (!FeatureQueryBuilder.RelationPatternRequiresIntersection(filter.RelationPattern))
        {
            return predicate;
        }

        var probe = filter.AntimeridianSplit
            ? $"({geometryColumn} && ST_GeometryN({filterGeometry}, 1) OR {geometryColumn} && ST_GeometryN({filterGeometry}, 2))"
            : $"{geometryColumn} && {filterGeometry}";
        return $"{probe} AND {predicate}";
    }
}

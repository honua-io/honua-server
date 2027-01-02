// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.TestKit.Attributes;

namespace Honua.Db.MySql.Tests;

public sealed class MySqlGeographicEnvelopeQueryTests
{
    private const int LayerId = 1;
    private static readonly BoundingBox World = BoundingBox.Create(-180, -90, 180, 90);

    private readonly MySqlFeatureQueryBuilder _builder = new(new MySqlLayerMappingRegistry(
    [
        new MySqlLayerMapping
        {
            LayerId = LayerId,
            TableName = "parcels",
            GeometryColumn = "geom",
            PrimaryKeyColumn = "id",
            Srid = 4326,
            AttributeColumns = [],
            GeometryType = GeometryType.Polygon
        }
    ]));

    [UnitTheory]
    [InlineData(SpatialRelationship.Contains)]
    [InlineData(SpatialRelationship.Within)]
    [InlineData(SpatialRelationship.Crosses)]
    [InlineData(SpatialRelationship.Touches)]
    [InlineData(SpatialRelationship.Overlaps)]
    [InlineData(SpatialRelationship.Disjoint)]
    [InlineData(SpatialRelationship.Equals)]
    public void BuildSelectQuery_WideGeographicEnvelopeExactRelations_BindTheUndividedBox(SpatialRelationship relationship)
    {
        var filter = WorldFilter(relationship);

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });

        Assert.Equal(filter.Geometry, Assert.IsType<byte[]>(Assert.Single(result.WhereParameters)));
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Intersects)]
    [InlineData(SpatialRelationship.EnvelopeIntersects)]
    public void BuildSelectQuery_WideGeographicEnvelopeIndexRelations_BindTwoHalves(SpatialRelationship relationship)
    {
        var filter = WorldFilter(relationship);

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });

        var wkb = Assert.IsType<byte[]>(Assert.Single(result.WhereParameters));
        Assert.Equal(6u, BinaryPrimitives.ReadUInt32LittleEndian(wkb.AsSpan(1)));
    }

    [UnitTheory]
    [InlineData(SpatialRelationship.Contains)]
    [InlineData(SpatialRelationship.Intersects)]
    public void BuildSelectQuery_AntimeridianCrossingBox_BindsBothHalvesUnchanged(SpatialRelationship relationship)
    {
        var halves = EnvelopeWkb.MultiPolygon(BoundingBox.Create(170, -20, 180, 20), BoundingBox.Create(-180, -20, -170, 20));
        var filter = SpatialFilter.Create(halves, relationship, srid: 4326) with { AntimeridianSplit = true };

        var result = _builder.BuildSelectQuery(LayerId, new FeatureQuery { SpatialFilter = filter });

        Assert.Equal(halves, Assert.IsType<byte[]>(Assert.Single(result.WhereParameters)));
    }

    private static SpatialFilter WorldFilter(SpatialRelationship relationship)
        => SpatialFilter.Create(
            geometry: EnvelopeWkb.Polygon(World),
            spatialRelationship: relationship,
            srid: 4326,
            isSimpleEnvelope: true,
            envelopeMinX: World.MinX,
            envelopeMinY: World.MinY,
            envelopeMaxX: World.MaxX,
            envelopeMaxY: World.MaxY);
}

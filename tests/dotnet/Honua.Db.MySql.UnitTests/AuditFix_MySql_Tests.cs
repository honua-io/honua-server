// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.MySql.Queries.Filters;

namespace Honua.Db.MySql.Tests;

[Trait("Tier", "Fast")]
public sealed class AuditFix_MySql_Tests
{
    private static readonly MetadataV2Object Resource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "resource:parcels", Name = "parcels" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry, SemanticRoles = ["geometry.primary"] }
        ],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Polygon,
            PrimaryGeometryField = "geom"
        }
    };

    [Fact]
    public void TranslateGeometryLiteral_WithEmbeddedEwkbSrid_StripsSridFlag()
    {
        // Little-endian EWKB Point with SRID flag (0x20000001) + SRID 4326 + (1, 2)
        var ewkb = new byte[25];
        ewkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1, 4), 0x20000001u);
        BinaryPrimitives.WriteInt32LittleEndian(ewkb.AsSpan(5, 4), 4326);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(9, 8), 1.0);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(17, 8), 2.0);

        var predicate = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(ewkb, 4326, "WKB"));

        var fragment = new MySqlSqlFilterTranslator().Translate(predicate, Resource);

        var bound = Assert.IsType<byte[]>(Assert.Single(fragment.Parameters));
        var typeWord = BinaryPrimitives.ReadUInt32LittleEndian(bound.AsSpan(1, 4));
        Assert.Equal(0u, typeWord & 0x20000000u);
        Assert.Equal(1u, typeWord);
    }

    [Fact]
    public void TranslateGeometryLiteral_WithZOrdinates_ThrowsNotSupportedException()
    {
        // ISO WKB PointZ (type 1001)
        var wkbZ = new byte[29];
        wkbZ[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkbZ.AsSpan(1, 4), 1001u);

        var predicate = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geom"),
            new GeometryLiteral(wkbZ, 4326, "WKB"));

        Assert.Throws<NotSupportedException>(() => new MySqlSqlFilterTranslator().Translate(predicate, Resource));
    }
}

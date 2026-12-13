// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.SqlServer.Features.FeatureStore.Services;

namespace Honua.Db.SqlServer.Tests;

[Trait("Tier", "Fast")]
public sealed class AuditFix_SqlServer_Tests
{
    [Fact]
    public void NormalizeToCcwExterior_EwkbPointZm_RewritesToIsoWkbType3001()
    {
        // Little-endian EWKB PointZM (0xC0000001) without SRID: 1 + 4 + 32 = 37 bytes
        var ewkb = new byte[37];
        ewkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1, 4), 0xC0000001u);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(5, 8), 1.0);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(13, 8), 2.0);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(21, 8), 3.0);
        BinaryPrimitives.WriteDoubleLittleEndian(ewkb.AsSpan(29, 8), 4.0);

        var normalized = SqlServerGeographyWinding.NormalizeToCcwExterior(ewkb);
        var typeWord = BinaryPrimitives.ReadUInt32LittleEndian(normalized.AsSpan(1, 4));

        Assert.Equal(3001u, typeWord);
    }

    [Fact]
    public void BuildObjectIdsQuery_LimitZero_DoesNotEmitFetchNextZero()
    {
        var mapping = SqlServerLayerMapping.FromStorage(
            1,
            new LayerStorageMapping(
                TableName: "places",
                SchemaName: "dbo",
                CatalogName: null,
                DatabaseName: null,
                PrimaryKeyColumn: "objectid",
                GeometryColumn: "geom",
                StorageSrid: 4326,
                ProviderOptions: null));

        var query = SqlServerFeatureQueryBuilder.BuildObjectIdsQuery(mapping, new FeatureQuery { Limit = 0 });

        Assert.DoesNotContain("FETCH NEXT", query.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHERE 1=0", query.Sql, StringComparison.Ordinal);
    }
}

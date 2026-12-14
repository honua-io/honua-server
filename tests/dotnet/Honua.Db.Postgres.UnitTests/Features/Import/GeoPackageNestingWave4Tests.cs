// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
[SecurityTest]
public sealed class GeoPackageNestingWave4Tests
{
    [UnitTest]
    public async Task GeoPackageRows_DeeplyNestedWkbGeometryCollection_ReturnsUnreadableFeatureWithoutStackOverflow()
    {
        var nestedDepth = BoundedGeometryNestingGuard.MaxWkbNestingDepth + 64;
        var gpkgBlob = BuildGeoPackageBlob(BuildNestedGeometryCollectionWkb(nestedDepth), srsId: 4326, includeEnvelope: false);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE features (geom BLOB, name TEXT); INSERT INTO features (geom, name) VALUES ($geom, 'nested');";
            create.Parameters.AddWithValue("$geom", gpkgBlob);
            await create.ExecuteNonQueryAsync();
        }

        await using var select = connection.CreateCommand();
        select.CommandText = "SELECT geom, name FROM features;";
        await using var reader = await select.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();

        var rows = new GeoPackageRows(geometryOrdinal: 0, layerSrid: 4326);
        var feature = rows.Read(reader, rowIndex: 0);

        feature.Should().BeOfType<UnreadableSourceFeature>();
    }

    [UnitTest]
    public async Task GeoPackageRows_ValidPointWithEnvelope_ReadsGeometryAndAppliesLayerSrid()
    {
        var pointWkb = new Point(-122.4, 37.8).AsBinary();
        var gpkgBlob = BuildGeoPackageBlob(pointWkb, srsId: 9999, includeEnvelope: true);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE features (geom BLOB, name TEXT); INSERT INTO features (geom, name) VALUES ($geom, 'ok');";
            create.Parameters.AddWithValue("$geom", gpkgBlob);
            await create.ExecuteNonQueryAsync();
        }

        await using var select = connection.CreateCommand();
        select.CommandText = "SELECT geom, name FROM features;";
        await using var reader = await select.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();

        var rows = new GeoPackageRows(geometryOrdinal: 0, layerSrid: 4326);
        var feature = rows.Read(reader, rowIndex: 0);

        feature.Should().NotBeOfType<UnreadableSourceFeature>();
        feature.Geometry.Should().BeOfType<Point>();
        feature.Geometry!.SRID.Should().Be(4326);
        feature.Attributes["name"].Should().Be("ok");
    }

    [UnitTest]
    public void ExtractWkbPayload_InvalidMagicOrEnvelopeIndicator_ThrowsArgumentException()
    {
        Action badMagic = () => _ = GeoPackageRows.ExtractWkbPayload([0x00, 0x00, 0x00, 0x01, 0, 0, 0, 0]);
        badMagic.Should().Throw<ArgumentException>();

        // Envelope indicator 5 (bits 3..1 = 0b101 -> flags = 0x0A) is invalid per OGC GeoPackage spec.
        Action badEnvelope = () => _ = GeoPackageRows.ExtractWkbPayload([(byte)'G', (byte)'P', 0x00, 0x0B, 0, 0, 0, 0]);
        badEnvelope.Should().Throw<ArgumentException>();

        // Envelope indicator 1 requires 32 envelope bytes (total header 40 bytes).
        Action truncatedEnvelope = () => _ = GeoPackageRows.ExtractWkbPayload([(byte)'G', (byte)'P', 0x00, 0x03, 0, 0, 0, 0, 1, 2, 3]);
        truncatedEnvelope.Should().Throw<ArgumentException>();
    }

    private static byte[] BuildGeoPackageBlob(byte[] wkb, int srsId, bool includeEnvelope)
    {
        var headerLength = includeEnvelope ? 8 + 32 : 8;
        var blob = new byte[headerLength + wkb.Length];
        blob[0] = (byte)'G';
        blob[1] = (byte)'P';
        blob[2] = 0x00;
        // Little-endian header (bit 0 = 1), envelope indicator 0 (none) or 1 (XY, 32 bytes).
        blob[3] = includeEnvelope ? (byte)0x03 : (byte)0x01;
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(4, 4), srsId);
        wkb.CopyTo(blob.AsSpan(headerLength));
        return blob;
    }

    private static byte[] BuildNestedGeometryCollectionWkb(int nestingDepth)
    {
        using var ms = new MemoryStream(nestingDepth * 9 + 21);
        using var writer = new BinaryWriter(ms);
        for (var i = 0; i < nestingDepth; i++)
        {
            writer.Write((byte)1); // little-endian
            writer.Write(7u);      // GeometryCollection
            writer.Write(1u);      // 1 child geometry
        }

        // Innermost Point(0, 0)
        writer.Write((byte)1);
        writer.Write(1u);
        writer.Write(0.0);
        writer.Write(0.0);
        return ms.ToArray();
    }
}

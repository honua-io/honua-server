// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.TestKit.Attributes;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.UnitTests.Features.Alerts;

public sealed class PostgresAlertEventQueryAndDagHardeningTests
{
    [UnitTest]
    public void AppendRuleFilters_OpsSource_FiltersBySourceColumnInsteadOfNullRuleId()
    {
        var sql = new StringBuilder("WHERE 1=1");
        using var command = new NpgsqlCommand();

        PostgresAlertEventQuery.AppendRuleFilters(new AlertEventFilter { Source = AlertEventSource.Ops }, sql, command);

        sql.ToString().Should().Contain("AND e.source = 'ops'");
        sql.ToString().Should().NotContain("e.rule_id IS NULL");
    }

    [UnitTest]
    public void AppendRuleFilters_GisSource_ExcludesOpsWithoutDroppingRetainedDeletedRuleEvents()
    {
        var sql = new StringBuilder("WHERE 1=1");
        using var command = new NpgsqlCommand();

        PostgresAlertEventQuery.AppendRuleFilters(new AlertEventFilter { Source = AlertEventSource.Gis }, sql, command);

        sql.ToString().Should().Contain("AND (e.source IS NULL OR e.source <> 'ops')");
        sql.ToString().Should().NotContain("e.rule_id IS NOT NULL");
    }

    [UnitTest]
    public void GeoServicesFeatureServerDagSource_ConvertScalar_PreservesInt64Precision()
    {
        const long largeId = 9_007_199_254_740_993L;
        using var doc = JsonDocument.Parse($$"""{"small":42,"large":{{largeId}},"decimal":12.5}""");

        var small = GeoServicesFeatureServerDagSource.ConvertScalar(doc.RootElement.GetProperty("small"));
        var large = GeoServicesFeatureServerDagSource.ConvertScalar(doc.RootElement.GetProperty("large"));
        var fractional = GeoServicesFeatureServerDagSource.ConvertScalar(doc.RootElement.GetProperty("decimal"));

        small.Should().BeOfType<long>().Which.Should().Be(42L);
        large.Should().BeOfType<long>().Which.Should().Be(largeId);
        fractional.Should().BeOfType<double>().Which.Should().Be(12.5d);
    }

    [UnitTest]
    public void ReadRasterGeometryColumn_GeometryAtOrAboveBufferSize_SkipsNonPointWithoutAllocating()
    {
        var nonPointWkb = new byte[51];
        for (var i = 0; i < nonPointWkb.Length; i++)
        {
            nonPointWkb[i] = (byte)(i + 1);
        }

        var received = new List<byte[]>();
        var batch = new RasterPointBatch(8, span => received.Add(span.ToArray()), (_, _) => { });
        using var reader = CreateGeometryBytesReader(nonPointWkb);

        var omitted = PostgresStorageMappedFeatureReader.ReadRasterGeometryColumn(reader, new byte[42], batch);

        omitted.Should().BeFalse();
        received.Should().BeEmpty();
        reader.DidNotReceive().GetFieldValue<byte[]>(1);
    }

    [UnitTest]
    public void ReadRasterGeometryColumn_MultiPointAboveBufferSize_IsReadInFull()
    {
        var multiPoint = new NetTopologySuite.Geometries.GeometryFactory(new(), 4326)
            .CreateMultiPointFromCoords([new(1, 2), new(3, 4), new(5, 6)]);
        var ewkb = new NetTopologySuite.IO.WKBWriter(NetTopologySuite.IO.ByteOrder.LittleEndian, handleSRID: true).Write(multiPoint);
        var received = new List<byte[]>();
        var batch = new RasterPointBatch(8, span => received.Add(span.ToArray()), (_, _) => { });
        using var reader = CreateGeometryBytesReader(ewkb);

        var omitted = PostgresStorageMappedFeatureReader.ReadRasterGeometryColumn(reader, new byte[42], batch);

        omitted.Should().BeFalse();
        received.Should().ContainSingle().Which.Should().Equal(ewkb);
    }

    [UnitTest]
    public void ReadRasterGeometryColumn_EmptyGeometryPayload_IncrementsOmittedCount()
    {
        var received = new List<byte[]>();
        var batch = new RasterPointBatch(8, span => received.Add(span.ToArray()), (_, _) => { });
        using var reader = CreateGeometryBytesReader([]);

        var omitted = PostgresStorageMappedFeatureReader.ReadRasterGeometryColumn(reader, new byte[42], batch);

        omitted.Should().BeTrue();
        received.Should().BeEmpty();
    }

    private static DbDataReader CreateGeometryBytesReader(byte[] payload)
    {
        var reader = Substitute.For<DbDataReader>();
        reader.GetBytes(1, Arg.Any<long>(), Arg.Any<byte[]?>(), Arg.Any<int>(), Arg.Any<int>())
            .Returns(call =>
            {
                var dataOffset = (int)call.ArgAt<long>(1);
                var buffer = call.ArgAt<byte[]?>(2);
                var bufferOffset = call.ArgAt<int>(3);
                var length = call.ArgAt<int>(4);
                if (buffer is null)
                {
                    return payload.Length;
                }

                var toCopy = Math.Min(length, Math.Max(0, payload.Length - dataOffset));
                Array.Copy(payload, dataOffset, buffer, bufferOffset, toCopy);
                return toCopy;
            });
        reader.GetFieldValue<byte[]>(1).Returns(payload);
        return reader;
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Apache.Arrow;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.ParquetUnitSupport;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class GeoParquetQueryFormatterTests
{
    [UnitTest]
    public async Task FormatAsGeoParquet_DeclaredNumericPrecisionAndScale_WritesParquetDecimalWithExactValues()
    {
        var bigWhole = 9_007_199_254_740_993m;
        var preciseDecimal = 1_234_567_890_123_456.12345678m;
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?>
            {
                ["big_whole"] = bigWhole,
                ["amount"] = preciseDecimal
            }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("big_whole", MetadataV2FieldType.Decimal, sqlType: "numeric(20,0)"),
            Field("amount", MetadataV2FieldType.Decimal, sqlType: "numeric(24,8)"));

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var batchReader = reader.GetRecordBatchReader();
        using var batch = await batchReader.ReadNextRecordBatchAsync();
        batch!.Schema.GetFieldByName("big_whole").DataType.Should().BeEquivalentTo(new Apache.Arrow.Types.Decimal128Type(20, 0));
        batch.Schema.GetFieldByName("amount").DataType.Should().BeEquivalentTo(new Apache.Arrow.Types.Decimal128Type(24, 8));
        ((Decimal128Array)batch.Column("big_whole")).GetValue(0).Should().Be(bigWhole);
        ((Decimal128Array)batch.Column("amount")).GetValue(0).Should().Be(preciseDecimal);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_UnboundedNumeric_WritesUtf8StringWithExactDigits()
    {
        const string unsignedLongMax = "18446744073709551615";
        const string highPrecision = "12345678901234567890.123456789";
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?>
            {
                ["unsigned_id"] = unsignedLongMax,
                ["precise_text"] = highPrecision
            }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("unsigned_id", MetadataV2FieldType.Decimal, sqlType: "numeric"),
            Field("precise_text", MetadataV2FieldType.Decimal));

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var batchReader = reader.GetRecordBatchReader();
        using var batch = await batchReader.ReadNextRecordBatchAsync();
        batch!.Schema.GetFieldByName("unsigned_id").DataType.Should().Be(Apache.Arrow.Types.StringType.Default);
        batch.Schema.GetFieldByName("precise_text").DataType.Should().Be(Apache.Arrow.Types.StringType.Default);
        ((StringArray)batch.Column("unsigned_id")).GetString(0).Should().Be(unsignedLongMax);
        ((StringArray)batch.Column("precise_text")).GetString(0).Should().Be(highPrecision);
    }

    [UnitTheory]
    [InlineData("numeric(10,-2)", "12300")]
    [InlineData("numeric(4,6)", "0.001234")]
    public async Task FormatAsGeoParquet_SpecialPostgresNumericScale_WritesUtf8StringWithExactDigits(string sqlType, string expected)
    {
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?> { ["special"] = expected }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("special", MetadataV2FieldType.Decimal, sqlType: sqlType));

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var batchReader = reader.GetRecordBatchReader();
        using var batch = await batchReader.ReadNextRecordBatchAsync();
        batch!.Schema.GetFieldByName("special").DataType.Should().Be(Apache.Arrow.Types.StringType.Default);
        ((StringArray)batch.Column("special")).GetString(0).Should().Be(expected);
    }

    [UnitTest]
    public async Task FormatAsGeoParquet_FloatingPointInDeclaredDecimalColumn_ThrowsInvalidOperationException()
    {
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?> { ["amount"] = 1234.5678d }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("amount", MetadataV2FieldType.Decimal, sqlType: "numeric(10,4)"));

        var act = async () => await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Double*");
    }

    [UnitTheory]
    [InlineData("numeric(4,2)", "100.00")]
    [InlineData("numeric(6,2)", "1.234")]
    public async Task FormatAsGeoParquet_ValueExceedingDeclaredDecimalBounds_ThrowsInvalidOperationException(
        string sqlType,
        string value)
    {
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?> { ["amount"] = value }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("amount", MetadataV2FieldType.Decimal, sqlType: sqlType));

        var act = async () => await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*bounds*");
    }

    [UnitTheory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public async Task FormatAsGeoParquet_NonFiniteDecimalText_WritesNull(string raw)
    {
        var feature = Feature.Create(
            1,
            new WKBWriter().Write(new Point(0, 0)),
            new Dictionary<string, object?> { ["amount"] = raw }.ToImmutableDictionary());
        var resource = CreateLayer(
            Field("objectid", MetadataV2FieldType.BigInteger, nullable: false),
            Field("amount", MetadataV2FieldType.Decimal, sqlType: "numeric(10,2)"));

        var (payload, _) = await GeoParquetQueryFormatter.FormatAsGeoParquetAsync(
            new GeoParquetPage(QueryResult<Feature>.Create(1, [feature]), resource),
            new GeoParquetStreamEncodingOptions { ReturnGeometry = true, OutputSrid = 4326 });

        using var reader = ArrowParquetTestReader.Open(payload);
        using var batchReader = reader.GetRecordBatchReader();
        using var batch = await batchReader.ReadNextRecordBatchAsync();
        ((Decimal128Array)batch!.Column("amount")).IsNull(0).Should().BeTrue();
    }
}

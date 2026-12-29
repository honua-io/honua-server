// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.GeometryService;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.UnitTests.Features.FeatureStore;

[Trait("Tier", "Fast")]
public sealed class FileImportAndDbMiscWave4HardeningTests
{
    [UnitTheory]
    [InlineData("22P02")]
    [InlineData("22003")]
    [InlineData("23505")]
    [InlineData("23502")]
    [InlineData("XX000")]
    public void IsRowLevelWriteFailure_ReturnsTrueForRowLevelSqlStates(string sqlState)
    {
        var exception = new PostgresException("test", "ERROR", "ERROR", sqlState);

        Assert.True(StreamingFileImportService.IsRowLevelWriteFailure(exception));
    }

    [UnitTheory]
    [InlineData("40001")]
    [InlineData("57014")]
    [InlineData("55P03")]
    [InlineData("53100")]
    [InlineData("08006")]
    [InlineData("42P01")]
    public void IsRowLevelWriteFailure_ReturnsFalseForInfrastructureSqlStates(string sqlState)
    {
        var exception = new PostgresException("test", "ERROR", "ERROR", sqlState);

        Assert.False(StreamingFileImportService.IsRowLevelWriteFailure(exception));
    }

    [UnitTest]
    public void IsRowLevelWriteFailure_RejectsInfrastructureAndConnectionExceptions()
    {
        Assert.False(StreamingFileImportService.IsRowLevelWriteFailure(new InvalidOperationException("broken")));
        Assert.False(StreamingFileImportService.IsRowLevelWriteFailure(new NpgsqlException("network drop")));
        Assert.False(StreamingFileImportService.IsRowLevelWriteFailure(new TimeoutException("timeout")));
        Assert.True(StreamingFileImportService.IsRowLevelWriteFailure(new InvalidDataException("bad row")));
        Assert.True(StreamingFileImportService.IsRowLevelWriteFailure(new FormatException("bad format")));
    }

    [UnitTest]
    public void StatisticsValueConverter_PreservesBoolAndWidensSmallIntegerTypes()
    {
        Assert.Equal(true, StatisticsValueConverter.Convert(true));
        Assert.Equal(false, StatisticsValueConverter.Convert(false));
        Assert.Equal(42L, StatisticsValueConverter.Convert((short)42));
        Assert.Equal(7L, StatisticsValueConverter.Convert((byte)7));
    }

    [UnitTheory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void ValidateMaxSegmentLength_RejectsNonPositiveAndNonFiniteValues(double value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PostgresGeometryOperationService.ValidateMaxSegmentLength(value));
    }

    [UnitTest]
    public void ValidateMaxSegmentLength_AcceptsPositiveFiniteValue()
    {
        Assert.Null(Record.Exception(() => PostgresGeometryOperationService.ValidateMaxSegmentLength(1000d)));
    }

    [UnitTest]
    public void RasterLoggerEventIds_AreDisjointAcrossRasterAndImportLogs()
    {
        var rasterIds = ReadEventIds(typeof(PostgresRasterLog));
        var importIds = ReadEventIds(typeof(PostgresRasterImportLog));

        Assert.NotEmpty(rasterIds);
        Assert.NotEmpty(importIds);
        Assert.Empty(rasterIds.Intersect(importIds));
    }

    private static HashSet<int> ReadEventIds(Type logType)
        => [.. logType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Select(static method => method.GetCustomAttribute<LoggerMessageAttribute>())
            .Where(static attr => attr is not null)
            .Select(static attr => attr!.EventId)];
}

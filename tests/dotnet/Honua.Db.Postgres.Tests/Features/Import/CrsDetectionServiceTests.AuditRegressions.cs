// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.FileImport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

public partial class CrsDetectionServiceTests
{
    [Fact]
    public async Task DetectFromWktAsync_NestedMethodAndDatumEpsgWithoutTopLevelAuthority_IgnoresNestedCodes()
    {
        var projCrsWithNestedMethod = """
            PROJCRS["Custom Albers Without Top Authority",
                BASEGEOGCRS["NAD83",
                    DATUM["North American Datum 1983",
                        ELLIPSOID["GRS 1980",6378137,298.257222101]],
                    ID["EPSG",4269]],
                CONVERSION["Albers",
                    METHOD["Albers Equal Area",ID["EPSG",9822]],
                    PARAMETER["Latitude of false origin",23,ID["EPSG",8821]]],
                CS[Cartesian,2],
                AXIS["easting",east,ORDER[1]],
                AXIS["northing",north,ORDER[2]],
                LENGTHUNIT["metre",1]]
            """;

        var geogCsWithNestedDatum = """
            GEOGCS["Custom Geographic Without Top Authority",
                DATUM["North_American_Datum_1983",
                    SPHEROID["GRS 1980",6378137,298.257222101],
                    AUTHORITY["EPSG","6269"]],
                PRIMEM["Greenwich",0],
                UNIT["degree",0.0174532925199433]]
            """;

        (await _service!.DetectFromWktAsync(projCrsWithNestedMethod)).Should().BeNull();
        (await _service!.DetectFromWktAsync(geogCsWithNestedDatum)).Should().BeNull();
    }

    [Fact]
    public async Task DetectFromWktAsync_UpperCaseEsriWebMercatorName_ResolvesTo3857()
    {
        var wkt = """
            PROJCS["WGS_1984_WEB_MERCATOR",
                GEOGCS["GCS_WGS_1984",
                    DATUM["D_WGS_1984",
                        SPHEROID["WGS_1984",6378137.0,298.257223563]],
                    PRIMEM["Greenwich",0.0],
                    UNIT["Degree",0.0174532925199433]],
                PROJECTION["Mercator"],
                PARAMETER["False_Easting",0.0],
                PARAMETER["False_Northing",0.0],
                PARAMETER["Central_Meridian",0.0],
                PARAMETER["Standard_Parallel_1",0.0],
                UNIT["Meter",1.0]]
            """;

        var result = await _service!.DetectFromWktAsync(wkt);

        result.Should().Be(3857);
    }

    [Fact]
    public async Task DetectFromWktAsync_WktDatabaseLookupFailure_LogsAtWarningLevel()
    {
        var provider = CreateFailingProvider(new NpgsqlException("connection pool exhausted"));
        var logger = new CapturingLogger<CrsDetectionService>();
        var service = new CrsDetectionService(provider, logger);
        var wkt = """
            GEOGCS["Unlisted_Custom_CRS",
                DATUM["Custom",SPHEROID["Sphere",6371000,0]],
                PRIMEM["Greenwich",0],
                UNIT["degree",0.0174532925199433]]
            """;

        var result = await service.DetectFromWktAsync(wkt);

        result.Should().BeNull();
        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Warning && entry.Exception is NpgsqlException);
    }

    private static IAdoNetDatabaseConnectionProvider CreateFailingProvider(Exception exception)
    {
        var provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        provider.OpenConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<IDatabaseConnectionLease>(exception));
        return provider;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((logLevel, formatter(state, exception), exception));
    }
}

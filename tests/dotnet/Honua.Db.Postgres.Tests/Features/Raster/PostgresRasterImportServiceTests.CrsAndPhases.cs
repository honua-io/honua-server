// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterImportServiceTests
{
    private const string Wgs84Prj =
        """GEOGCS["WGS 84",DATUM["WGS_1984",SPHEROID["WGS 84",6378137,298.257223563]],PRIMEM["Greenwich",0],UNIT["degree",0.0174532925199433],AUTHORITY["EPSG","4326"]]""";

    [IntegrationTest]
    public async Task ImportAsync_PrjSidecarWithSingleConnectionPool_ResolvesSrid()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreatePngRasterFileAsync();
        await using var singleConnection = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 1,
            Timeout = 2,
        }.ConnectionString);
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);
            var provider = new FixtureConnectionProvider(singleConnection);
            var service = new PostgresRasterImportService(
                provider,
                new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
                NullLogger<PostgresRasterImportService>.Instance,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var result = await service.ImportAsync(CreateRequest(filePath, srid: 4326) with { Srid = null, PrjFileContent = Wgs84Prj });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.Srid.Should().Be(4326);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportAsync_WhenOverviewAndFootprintInsertsFail_LogsEachPhaseAndStillImports()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreatePngRasterFileAsync();
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await CreateRejectingPhaseTablesAsync(schemaName);
            await InsertLayerAsync(schemaName);
            var logger = new PhaseFailureLogger();
            var service = new PostgresRasterImportService(
                new FixtureConnectionProvider(fixture.DataSource),
                Substitute.For<ICrsDetectionService>(),
                logger,
                FixtureBypassDatabaseSchemaGuard.Instance,
                schemaName);

            var result = await service.ImportAsync(CreateRequest(filePath, srid: 4326) with { OverviewFactors = [2] });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.Warnings.Should().HaveCount(2).And.OnlyContain(warning => warning.Contains(PostgresErrorCodes.CheckViolation));
            logger.Failures.Select(failure => failure.Message).Should().SatisfyRespectively(
                overview => overview.Should().Contain("overview factor 2").And.Contain($"layer {LayerId}"),
                footprint => footprint.Should().Contain("footprint").And.Contain($"layer {LayerId}"));
            logger.Failures.Should().OnlyContain(failure => failure.Exception is PostgresException);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private async Task CreateRejectingPhaseTablesAsync(string schemaName)
    {
        await using var connection = await fixture.GetConnectionAsync(schemaName);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE raster_overviews (
                raster_data_id BIGINT NOT NULL,
                overview_factor INTEGER NOT NULL CHECK (overview_factor < 0),
                raster raster NOT NULL,
                ground_resolution DOUBLE PRECISION NOT NULL,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                UNIQUE (raster_data_id, overview_factor)
            );
            CREATE TABLE raster_footprints (
                raster_data_id BIGINT PRIMARY KEY,
                footprint geometry NOT NULL,
                seamline geometry,
                srid INTEGER NOT NULL CHECK (srid < 0),
                updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class PhaseFailureLogger : ILogger<PostgresRasterImportService>
    {
        public List<(string Message, Exception? Exception)> Failures { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Failures.Add((formatter(state, exception), exception));
            }
        }
    }
}

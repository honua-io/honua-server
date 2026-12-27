// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.UnitTests.Features.Infrastructure;

public sealed class PostgresLockAndTimeoutHardeningTests
{
    [UnitTest]
    public async Task ExecuteBoundedSnapshotScalarAsync_WithoutTransaction_ThrowsInvalidOperationException()
    {
        await using var command = new NpgsqlCommand("SELECT 1");

        var act = () => PostgreSqlLayerPublishingService.ExecuteBoundedSnapshotScalarAsync(
            command, timeoutSeconds: 10, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*publication transaction*");
    }

    [UnitTest]
    public async Task ReleaseRasterAdoptionLockAsync_WhenConnectionIsClosed_LogsWarningWithinBoundedTimeout()
    {
        var logger = Substitute.For<ILogger<PostgresCoreSchemaGuard>>();
        logger.IsEnabled(LogLevel.Warning).Returns(true);
        var manifest = new PostgresCoreSchemaMigrationManifest(
            "test", "snapshot", "packages", "raster", "sensors", "overviews", "footprints", "adoption", "lineage");
        var guard = new PostgresCoreSchemaGuard(manifest) { Logger = logger };
        await using var connection = new NpgsqlConnection("Host=localhost;Database=unused");

        PostgresCoreSchemaGuard.RasterAdoptionUnlockTimeout.Should().BeGreaterThan(TimeSpan.Zero)
            .And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));

        await guard.ReleaseRasterAdoptionLockAsync(connection);

        logger.Received(1).Log(
            LogLevel.Warning,
            Arg.Is<EventId>(static id => id.Id == 8699),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [UnitTest]
    public void ImportSourceScopes_RecordAsync_AcceptsCancellationToken()
    {
        Func<ImportSourceScopeWrite, CancellationToken, Task> record = ImportSourceScopes.RecordAsync;
        record.Should().NotBeNull();
    }
}

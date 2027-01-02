// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Raster;

public sealed partial class PostgresRasterImportServiceTests
{
    [IntegrationTest]
    public async Task ImportAsync_WhileAnotherImportHoldsTheLayer_ReturnsLayerBusyPromptly()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresRasterImportServiceTests));
        var filePath = await CreatePngRasterFileAsync();
        try
        {
            await CreateRasterImportSchemaAsync(schemaName);
            await InsertLayerAsync(schemaName);
            await using var holder = await fixture.GetConnectionAsync(schemaName);
            await using var holding = await holder.BeginTransactionAsync();
            await using (var command = holder.CreateCommand())
            {
                command.Transaction = holding;
                command.CommandText = "SELECT pg_advisory_xact_lock(@namespace, @layerId);";
                command.Parameters.AddWithValue("namespace", PostgresRasterImportService.RasterImportLayerLockNamespace);
                command.Parameters.AddWithValue("layerId", LayerId);
                await command.ExecuteNonQueryAsync();
            }

            var service = CreateService(schemaName);
            var waited = Stopwatch.StartNew();
            var refused = await service.ImportAsync(
                CreateRequest(filePath, srid: 4326) with { LayerBusyWait = TimeSpan.FromSeconds(5) });
            waited.Stop();
            await holding.RollbackAsync();
            var retried = await service.ImportAsync(CreateRequest(filePath, srid: 4326));

            refused.Success.Should().BeFalse();
            refused.FailureKind.Should().Be(RasterImportFailureKind.LayerBusy);
            waited.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "the refusal must come before the 30-second command timeout");
            retried.Success.Should().BeTrue(retried.ErrorMessage);
            (await CountLayerRastersAsync(schemaName)).Should().Be(1);
        }
        finally
        {
            TryDeleteFile(filePath);
            await fixture.DropSchemaAsync(schemaName);
        }
    }
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class StreamingFileImportStagingTableTests
{
    public static TheoryData<string> PublishedRelations => new()
    {
        OverwriteGuardPhysicalTable,
        GeometryFamilyViewNames.ViewName(OverwriteGuardPhysicalTable, "Point"),
    };

    [IntegrationTheory]
    [MemberData(nameof(PublishedRelations))]
    public Task ImportFileAsync_ReplaceForAServiceThatDoesNotPublishTheTable_LeavesLiveRows(string publishedRelation)
        => AssertReplaceForAnotherServiceIsRefusedAsync((schema, owner) =>
        {
            CatalogLayer(owner, schema, publishedRelation);
            return ReplaceForServiceAsync(schema, $"other_{Guid.NewGuid():N}");
        });

    [IntegrationTest]
    public Task ImportFileAsync_AnotherServicePublishesTheTableDuringTheReplace_LeavesLiveRows()
        => AssertReplaceForAnotherServiceIsRefusedAsync((schema, owner) =>
        {
            var cataloged = false;
            return ReplaceForServiceAsync(schema, $"other_{Guid.NewGuid():N}", new InlineImportProgress(value =>
            {
                if (!cataloged && value.BatchesCommitted > 0)
                {
                    cataloged = true;
                    CatalogLayer(owner, schema, OverwriteGuardPhysicalTable);
                }
            }));
        });

    private async Task AssertReplaceForAnotherServiceIsRefusedAsync(Func<string, string, Task<ImportResult>> replaceForAnotherService)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("replace_other_service");
        var owner = $"owner_{Guid.NewGuid():N}";
        try
        {
            await EnsureImportFunctionsAsync();
            await SeedOverwriteGuardTargetAsync(schema);
            await MarkImporterOwnedAsync(schema, OverwriteGuardPhysicalTable);
            var before = await ReadOverwriteGuardRowsAsync(schema);

            var result = await replaceForAnotherService(schema, owner);

            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(ImportValidationErrorCodes.TargetPublishedElsewhere);
            result.ErrorMessage.Should().Contain(owner);
            (await ReadOverwriteGuardRowsAsync(schema)).Should().Equal(before);
            (await StagingRelationsAsync(schema)).Should().BeEmpty();

            var ownersReplace = await ReplaceForServiceAsync(schema, owner);

            ownersReplace.Success.Should().BeTrue(ownersReplace.ErrorMessage);
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"""
                DELETE FROM honua.layers WHERE layer_name = '{owner}';
                DELETE FROM honua.services WHERE service_name = '{owner}';
                """);
            await fixture.DropSchemaAsync(schema);
        }
    }

    private async Task<ImportResult> ReplaceForServiceAsync(string schema, string serviceName, InlineImportProgress? progress = null)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(PointGeoJson));
        var service = CreateStreamingService(
            new TestConnectionProvider(fixture.DataSource, schema), schema, ImportLimits.Default with { BatchSize = 1 });
        return await service.ImportFileAsync(
            new ImportRequest
            {
                FileStream = stream,
                FileName = "points.geojson",
                TableName = OverwriteGuardLogicalTable,
                TargetSchema = schema,
                SourceSrid = 4326,
                TargetSrid = 4326,
                LoadMode = ImportLoadMode.Replace,
                PublishingServiceName = serviceName,
            },
            progress);
    }

    // Synchronous because an import reports its progress synchronously, part way through the load.
    private void CatalogLayer(string serviceName, string schema, string relation)
    {
        using var connection = fixture.DataSource.OpenConnection();
        using var command = new NpgsqlCommand("""
            INSERT INTO honua.services (service_name) VALUES (@service);
            WITH layer AS (
                INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_type, srid, storage_srid, primary_key_column)
                SELECT COALESCE(max(layer_id), 0) + 100000, @service, @schema, @relation, 'Geometry', 4326, 4326, 'id' FROM honua.layers
                RETURNING layer_id)
            INSERT INTO honua.service_layers (service_name, layer_id, layer_order) SELECT @service, layer_id, 0 FROM layer;
            """, connection);
        command.Parameters.AddWithValue("service", serviceName);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("relation", relation);
        command.ExecuteNonQuery();
    }
}

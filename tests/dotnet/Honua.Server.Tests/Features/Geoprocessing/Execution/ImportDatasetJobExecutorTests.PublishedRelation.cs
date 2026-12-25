// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class ImportDatasetJobExecutorTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_RerunOfATableKeptUnderItsEarlierLongName_RefreshesTheNamespacedLayer()
    {
        _tableName = $"import_long_name_{Guid.NewGuid():N}";
        var layerId = await PublishStagedSourceAsync("maps");
        await KeepTheTableUnderItsEarlierNameAsync();
        await StageReplacementSourceAsync();

        var rerun = await RunForTenantAsync(OwningTenant, BuildBaseParameters());

        rerun.Status.Should().Be(ExecutionJobStatus.Succeeded, rerun.ErrorMessage);
        (await CountServedFeaturesAsync(layerId)).Should().Be(1, "the layer's snapshot follows the replaced rows");
        PublishedService().Metadata.Namespace.Should().Be("maps");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_RerunOfATablePublishedOnlyThroughAGeometryFamilyView_RefreshesTheNamespacedLayer()
    {
        await StageMixedGeometrySourceAsync("Earlier point", "Earlier line");
        var layerId = await PublishStagedSourceAsync("maps", geometryType: "Point");
        (await CountServedFeaturesAsync(layerId)).Should().Be(1);
        await StagePointsAndLineAsync();

        var rerun = await RunForTenantAsync(OwningTenant, BuildBaseParameters());

        rerun.Status.Should().Be(ExecutionJobStatus.Succeeded, rerun.ErrorMessage);
        (await ReadImportedNamesAsync()).Should().Equal("Later point", "Second point", "Later line");
        (await CountServedFeaturesAsync(layerId)).Should().Be(2, "the layer serves the points of the replaced rows");
    }

    private Task StagePointsAndLineAsync() => File.WriteAllTextAsync(_stagedFilePath, """
        {"type":"FeatureCollection","features":[
        {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"name":"Later point"}},
        {"type":"Feature","geometry":{"type":"Point","coordinates":[12,22]},"properties":{"name":"Second point"}},
        {"type":"Feature","geometry":{"type":"LineString","coordinates":[[10,20],[11,21]]},"properties":{"name":"Later line"}}]}
        """);

    private async Task KeepTheTableUnderItsEarlierNameAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            ALTER TABLE {QuoteIdentifier(_operationalSchema)}.{QuoteIdentifier(ImportedTableNames.Current(_tableName))}
                RENAME TO {QuoteIdentifier(ImportedTableNames.Legacy(_tableName))};
            """, connection);
        await command.ExecuteNonQueryAsync();
        await using var rename = new NpgsqlCommand("""
            WITH layer AS (
                UPDATE honua.layers SET table_name = @earlier WHERE table_schema = @schema AND table_name = @current RETURNING 1)
            UPDATE honua.imported_dataset_spatial_metadata SET table_name = @earlier WHERE schema_name = @schema AND table_name = @current
            """, connection);
        rename.Parameters.AddWithValue("earlier", ImportedTableNames.Legacy(_tableName));
        rename.Parameters.AddWithValue("schema", _operationalSchema);
        rename.Parameters.AddWithValue("current", ImportedTableNames.Current(_tableName));
        (await rename.ExecuteNonQueryAsync()).Should().Be(1);
    }
}

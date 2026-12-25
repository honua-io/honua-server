// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class ImportDatasetJobExecutorTests
{
    private const string OwningTenant = "public";

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("maps")]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_RerunIntoTheServiceThatPublishesTheTable_ReplacesTheRowsAndRefreshesTheLayer(string? serviceNamespace)
    {
        var layerId = await PublishStagedSourceAsync(serviceNamespace);
        await StageReplacementSourceAsync();

        var rerun = await RunForTenantAsync(OwningTenant, BuildBaseParameters());

        rerun.Status.Should().Be(ExecutionJobStatus.Succeeded, rerun.ErrorMessage);
        (await ReadImportedNamesAsync()).Should().Equal("Delta");
        (await ReadPublishedLayerIdAsync()).Should().Be(layerId);
        (await CountServedFeaturesAsync(layerId)).Should().Be(1, "the layer's snapshot follows the replaced rows");
        PublishedService().Metadata.Namespace.Should().Be(serviceNamespace);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_RerunByAnotherTenant_KeepsTheRowsOfTheNamespacedService()
    {
        var layerId = await PublishStagedSourceAsync("maps");
        var rowsBefore = await ReadImportedNamesAsync();
        await StageReplacementSourceAsync();

        var rerun = await RunForTenantAsync("someone-else", BuildBaseParameters());

        rerun.Status.Should().Be(ExecutionJobStatus.Failed);
        rerun.ErrorMessage.Should().Contain("destination denied");
        (await ReadImportedNamesAsync()).Should().Equal(rowsBefore);
        (await CountServedFeaturesAsync(layerId)).Should().Be(rowsBefore.Length);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task RequireImportCanBePublishedAsync_AnotherTenantsNamespacedService_IsRefused()
    {
        await PublishStagedSourceAsync("maps");

        var owner = () => RequireRefreshAdmittedAsync(OwningTenant);
        var stranger = () => RequireRefreshAdmittedAsync("someone-else");

        await owner.Should().NotThrowAsync();
        await stranger.Should().ThrowAsync<LayerPublishingException>();
    }

    private async Task RequireRefreshAdmittedAsync(string tenantId)
    {
        using var scope = _fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<RequestTenantContext>().Set(tenantId, TenantContextSource.Header);
        await scope.ServiceProvider.GetRequiredService<ILayerPublishingService>().RequireImportCanBePublishedAsync(
            _fixture.Postgres.ConnectionString,
            new LayerPublishRequest
            {
                Schema = _operationalSchema,
                Table = ImportedTableNames.Current(_tableName),
                LayerName = $"Layer {_tableName}",
                ServiceName = _serviceName,
                RefreshesPublishedLayer = true
            });
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_NewTableIntoANamespacedService_IsRefusedBeforeImporting()
    {
        await PublishStagedSourceAsync("maps");
        var newTable = $"import_{Guid.NewGuid():N}";
        var parameters = BuildBaseParameters();
        parameters[InputKey("tableName")] = newTable;

        var result = await RunForTenantAsync(OwningTenant, parameters);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("different publication scope");
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass(@table) IS NULL", connection);
        command.Parameters.AddWithValue(
            "table", $"{QuoteIdentifier(_operationalSchema)}.{QuoteIdentifier(ImportedTableNames.Current(newTable))}");
        (await command.ExecuteScalarAsync()).Should().Be(true);
    }

    // Each tenant stages its files in its own directory.
    private async Task<JobExecutionResult> RunForTenantAsync(string tenantId, Dictionary<string, string> parameters)
    {
        var tenantStaging = Directory.CreateDirectory(Path.Join(StagingDirectory, tenantId));
        var stagedForTenant = Path.Join(tenantStaging.FullName, Path.GetFileName(_stagedFilePath));
        File.Copy(_stagedFilePath, stagedForTenant, overwrite: true);
        try
        {
            parameters[InputKey("sourcePath")] = stagedForTenant;
            return await RunAsAsync(
                SubmitterOf("admin", tenantId), BuildJobRecord(parameters), new RecordingJobExecutionContext("import-for-tenant"));
        }
        finally
        {
            File.Delete(stagedForTenant);
        }
    }

    private async Task<int> PublishStagedSourceAsync(string? serviceNamespace, string? geometryType = null)
    {
        using var job = JobSecurityScope.Begin(SubmitterOf("admin", OwningTenant));
        using var scope = _fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<RequestTenantContext>().Set(OwningTenant, TenantContextSource.Default);
        var imported = await services.GetRequiredService<IFileImportService>().ImportFileAsync(new ImportRequest
        {
            LocalFilePath = _stagedFilePath,
            FileName = "import_dataset.geojson",
            TableName = _tableName,
            TargetSchema = _operationalSchema,
            TargetSrid = 4326
        });
        imported.Success.Should().BeTrue(imported.ErrorMessage);
        var published = await services.GetRequiredService<ILayerPublishingService>().PublishLayerAsync(
            await services.GetRequiredService<ISecureConnectionResolver>().ResolveConnectionStringAsync(_connectionId),
            new LayerPublishRequest
            {
                Schema = _operationalSchema,
                Table = imported.PhysicalTableName!,
                LayerName = $"Layer {_tableName}",
                GeometryColumn = "geometry",
                PrimaryKey = "id",
                GeometryType = geometryType,
                Srid = 4326,
                ServiceName = _serviceName,
                ConnectionId = _connectionId,
                Namespace = serviceNamespace,
                Enabled = true
            });
        return published.StorageLayerId;
    }

    private Honua.Core.Features.Metadata.Domain.V2.MetadataV2Service PublishedService()
        => _fixture.GetCurrentV2GraphSnapshot().Graph.Services.Single(service => service.Metadata.Name == _serviceName);

    private async Task<long> CountServedFeaturesAsync(int layerId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM features WHERE layer_id = @layerId", connection);
        command.Parameters.AddWithValue("layerId", layerId);
        return (long)(await command.ExecuteScalarAsync())!;
    }
}

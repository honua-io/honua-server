// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Infrastructure.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiProcesses)]
public sealed partial class ImportDatasetJobExecutorTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture;
    private readonly string _operationalSchema = $"import_job_{Guid.NewGuid():N}";
    private Guid _connectionId;
    private string _stagedFilePath = string.Empty;
    private string _tableName = string.Empty;
    private string _serviceName = string.Empty;

    public ImportDatasetJobExecutorTests()
    {
        // The production secure resolver permits configured operational schemas,
        // never the metadata schema. This host owns its import/publication schema.
        _fixture = new WebAppFixture().ConfigureServices(services =>
            services.AddSingleton(new PostgresSchemaConfiguration(
                PostgresSchemaConfiguration.DefaultMetadataSchema,
                _operationalSchema,
                [_operationalSchema, "public"])));
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _tableName = $"import_{Guid.NewGuid():N}";
        _serviceName = $"svc_{Guid.NewGuid():N}";

        await _fixture.Postgres.CreateSchemaUnderLockAsync(_operationalSchema);
        await _fixture.Postgres.RunUnderSchemaMutationLockAsync(async () =>
        {
            await using var connection = await _fixture.Postgres.GetConnectionAsync();
            await using var command = connection.CreateCommand();
            var seededSchema = _fixture.CurrentSchema
                ?? throw new InvalidOperationException("The fixture schema was not initialized.");
            command.CommandText = $"""
                CREATE TABLE {QuoteIdentifier(_operationalSchema)}.features
                (LIKE {QuoteIdentifier(seededSchema)}.features INCLUDING ALL);
                """;
            await command.ExecuteNonQueryAsync();
        });

        await CreateSecureConnectionAsync(_fixture.Postgres.ConnectionString);
        _stagedFilePath = StageGeoJsonSource();
    }

    public async Task DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(_stagedFilePath) && File.Exists(_stagedFilePath))
        {
            File.Delete(_stagedFilePath);
        }

        try
        {
            await _fixture.Postgres.DropSchemaAsync(_operationalSchema);
        }
        finally
        {
            await _fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_StagedGeoJson_ImportsFlattensRefreshesAndRecordsProvenance()
    {
        // Arrange — RunAsAsync resolves the executor exactly as the worker host would.
        var context = new RecordingJobExecutionContext("op-import-dataset");
        var job = BuildJobRecord();

        // Act — run the full durable pipeline end-to-end.
        var result = await RunAsAsync("admin", job, context);

        // Assert — terminal success and ordered progress to 100%.
        result.Status.Should().Be(
            ExecutionJobStatus.Succeeded,
            $"executor reported: {result.ErrorMessage}");
        context.Progress.Should().NotBeEmpty();
        context.Progress[^1].Percent.Should().Be(100);

        // The flatten step published a typed layer; the imported table and the
        // catalog layer row both exist and the features are queryable.
        await AssertImportedTableHasRowsAsync();
        var layerId = await ReadPublishedLayerIdAsync();
        layerId.Should().BePositive("the flatten step must publish a typed catalog layer");
        var featureSchema = _fixture.CurrentSchema
            ?? throw new InvalidOperationException("The fixture schema was not initialized.");
        await using (var connection = await _fixture.Postgres.GetConnectionAsync(featureSchema))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId";
            command.Parameters.AddWithValue("layerId", layerId);
            (await command.ExecuteScalarAsync()).Should().Be(3L,
                "all three imported features must be materialized in the server feature-store schema");
        }

        // Published fields are the key and the typed attributes; the properties document would
        // carry attributes the layer hides, and created_at is bookkeeping.
        (await PublishedFieldNamesAsync(layerId)).Should().Contain("name").And.NotContain(["properties", "created_at"]);

        // The extent-refresh step populated a non-null layer extent.
        var hasExtent = await LayerHasExtentAsync(layerId);
        hasExtent.Should().BeTrue("the extent refresh step must compute the layer extent");

        // The provenance step emitted exactly one provenance artifact describing
        // the import lineage.
        context.Artifacts.Should().ContainSingle();
        var provenanceUri = context.Artifacts[0];
        provenanceUri.Should().StartWith("data:application/json;base64,");

        var base64 = provenanceUri["data:application/json;base64,".Length..];
        using var doc = JsonDocument.Parse(Convert.FromBase64String(base64));
        doc.RootElement.GetProperty("type").GetString().Should().Be("ImportProvenance");
        doc.RootElement.GetProperty("processId").GetString().Should().Be("import.dataset");
        doc.RootElement.GetProperty("featureCount").GetInt32().Should().Be(3);
        doc.RootElement.GetProperty("layerId").GetInt32().Should().Be(layerId);

        // A structured provenance log entry was recorded through the substrate.
        context.Logs.Should().Contain(entry => entry.Phase == "Provenance");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_MissingRequiredInput_FailsWithoutPublishing()
    {
        var context = new RecordingJobExecutionContext("op-import-missing");

        // Omit the required 'layerName' input.
        var parameters = BuildBaseParameters();
        parameters.Remove($"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.layerName");
        var job = BuildJobRecord(parameters);

        var result = await RunAsAsync("admin", job, context);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("layerName");
        context.Artifacts.Should().BeEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_SecondRun_ReplacesTheRowsAndRefreshesTheLayerItPublished()
    {
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-first"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        var layerId = await ReadPublishedLayerIdAsync();
        await File.WriteAllTextAsync(_stagedFilePath, """
            {"type":"FeatureCollection","features":[
            {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"id":9,"name":"Delta"}}]}
            """);

        var second = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-second"));

        second.Status.Should().Be(ExecutionJobStatus.Succeeded, second.ErrorMessage);
        (await ReadPublishedLayerIdAsync()).Should().Be(layerId);
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId";
        command.Parameters.AddWithValue("layerId", layerId);
        (await command.ExecuteScalarAsync()).Should().Be(1L, "the layer's snapshot follows the replaced rows");
    }

    [IntegrationTheory]
    [InlineData("as-configured")]
    [InlineData("upper-case")]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_SecondRunBySubmitterWithoutWriteAccessToThePublishedLayer_IsRefusedAndKeepsTheRows(
        string schemaSpelling)
    {
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-owner"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        var layerId = await ReadPublishedLayerIdAsync();
        await File.WriteAllTextAsync(_stagedFilePath, """
            {"type":"FeatureCollection","features":[
            {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"id":9,"name":"Delta"}}]}
            """);

        var parameters = BuildBaseParameters();
        if (schemaSpelling == "upper-case")
        {
            parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.targetSchema"] =
                _operationalSchema.ToUpperInvariant();
        }

        var second = await RunAsAsync("analyst", BuildJobRecord(parameters), new RecordingJobExecutionContext("import-other"));

        second.Status.Should().Be(ExecutionJobStatus.Failed);
        second.ErrorMessage.Should().Contain("destination denied");
        (await ReadPublishedLayerIdAsync()).Should().Be(layerId);
        await AssertImportedTableHasRowsAsync();
        (await PublishedFieldNamesAsync(layerId)).Should().Contain("name");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId";
        command.Parameters.AddWithValue("layerId", layerId);
        (await command.ExecuteScalarAsync()).Should().Be(3L, "the refused run must not touch the layer's rows");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_SecondRunTargetingDifferentService_DoesNotRefreshOtherServicesLayer()
    {
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-svc-a"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        var layerId = await ReadPublishedLayerIdAsync();
        await StageReplacementSourceAsync();

        var parameters = BuildBaseParameters();
        parameters[$"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.serviceName"] = $"other_{Guid.NewGuid():N}";
        var second = await RunAsAsync("admin", BuildJobRecord(parameters), new RecordingJobExecutionContext("import-svc-b"));

        second.Status.Should().Be(ExecutionJobStatus.Failed);
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId";
        command.Parameters.AddWithValue("layerId", layerId);
        (await command.ExecuteScalarAsync()).Should().Be(3L, "another service's published layer must not be refreshed");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_WithoutSubmitter_IsRefusedBeforeImporting()
    {
        var executor = _fixture.Services.GetRequiredService<ImportDatasetJobExecutor>();

        var result = await executor.ExecuteAsync(BuildJobRecord(), new RecordingJobExecutionContext("import-anonymous"), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("destination denied");
        (await ReadPublishedLayerIdAsync()).Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_TablePublishedByAnotherService_KeepsTheRowsAlreadyInTheTable()
    {
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-kept-first"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        var rowsBefore = await ReadImportedNamesAsync();
        rowsBefore.Should().HaveCount(3);
        await StageReplacementSourceAsync();

        var otherService = BuildBaseParameters();
        otherService[InputKey("serviceName")] = $"other_{Guid.NewGuid():N}";
        var publishedElsewhere = await RunAsAsync("admin", BuildJobRecord(otherService), new RecordingJobExecutionContext("import-kept-service"));

        publishedElsewhere.Status.Should().Be(ExecutionJobStatus.Failed);
        (await ReadImportedNamesAsync()).Should().Equal(
            rowsBefore, "an import refused because another service publishes the table must not replace its rows");
        publishedElsewhere.ErrorMessage.Should().Contain("does not belong to the requested service");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ConnectionToAnotherDatabase_KeepsTheRowsAlreadyInTheTable()
    {
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-database-first"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        var rowsBefore = await ReadImportedNamesAsync();
        await StageReplacementSourceAsync();

        await CreateSecureConnectionAsync(new NpgsqlConnectionStringBuilder(_fixture.Postgres.ConnectionString) { Database = "postgres" }.ConnectionString);
        var otherDatabase = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-kept-connection"));

        otherDatabase.Status.Should().Be(ExecutionJobStatus.Failed);
        otherDatabase.ErrorMessage.Should().Contain("server's own database");
        (await ReadImportedNamesAsync()).Should().Equal(
            rowsBefore, "an import that names another database's connection must not replace this server's table");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_AfterARefusedServiceChange_TheOwningServiceStillReplacesTheRows()
    {
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-owner-first"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        await StageReplacementSourceAsync();
        var otherService = BuildBaseParameters();
        otherService[InputKey("serviceName")] = $"other_{Guid.NewGuid():N}";
        (await RunAsAsync("admin", BuildJobRecord(otherService), new RecordingJobExecutionContext("import-owner-refused")))
            .Status.Should().Be(ExecutionJobStatus.Failed);

        var rerun = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-owner-rerun"));

        rerun.Status.Should().Be(ExecutionJobStatus.Succeeded, rerun.ErrorMessage);
        (await ReadImportedNamesAsync()).Should().Equal("Delta");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_RerunThroughAnotherConnectionToTheServerDatabase_RefreshesTheSameLayer()
    {
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-connection-first"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);
        var layerId = await ReadPublishedLayerIdAsync();
        await StageReplacementSourceAsync();
        await CreateSecureConnectionAsync(_fixture.Postgres.ConnectionString);

        var rerun = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-connection-rerun"));

        rerun.Status.Should().Be(ExecutionJobStatus.Succeeded, rerun.ErrorMessage);
        (await ReadPublishedLayerIdAsync()).Should().Be(layerId);
        (await ReadImportedNamesAsync()).Should().Equal("Delta");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ReplacementRowsOfSeveralGeometryTypes_KeepsTheRowsAlreadyInTheTable()
    {
        await StageMixedGeometrySourceAsync("Earlier point", "Earlier line");
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-mixed-first"));
        first.Status.Should().Be(ExecutionJobStatus.Failed, "one layer cannot serve several geometry types");
        first.ErrorMessage.Should().Contain("The table already holds the new rows");
        (await ReadImportedNamesAsync()).Should().Equal(["Earlier point", "Earlier line"], "a first import keeps its table to publish by type");
        await StageMixedGeometrySourceAsync("Later point", "Later line");

        var second = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-mixed-second"));

        second.Status.Should().Be(ExecutionJobStatus.Failed);
        (await ReadImportedNamesAsync()).Should().Equal("Earlier point", "Earlier line");
        second.ErrorMessage.Should().Contain("existing rows were kept");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ReplacementRowsOutsideTheServiceCoordinateSystem_KeepsTheRowsAlreadyInTheTable()
    {
        await using (var connection = await _fixture.Postgres.GetConnectionAsync())
        await using (var service = new NpgsqlCommand("INSERT INTO honua.services (service_name, srid) VALUES (@service, 2193)", connection))
        {
            service.Parameters.AddWithValue("service", _serviceName);
            await service.ExecuteNonQueryAsync();
        }

        (await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-area-first")))
            .Status.Should().Be(ExecutionJobStatus.Failed, "the rows lie outside the area the service's coordinate system covers");
        var rowsBefore = await ReadImportedNamesAsync();
        rowsBefore.Should().HaveCount(3);
        await StageReplacementSourceAsync();

        var second = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-area-second"));

        second.Status.Should().Be(ExecutionJobStatus.Failed);
        (await ReadImportedNamesAsync()).Should().Equal(rowsBefore);
        second.ErrorMessage.Should().Contain("existing rows were kept");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_GeometryColumnTheImportDoesNotCreate_IsRefusedBeforeImporting()
    {
        var parameters = BuildBaseParameters();
        parameters[InputKey("geometryColumn")] = "shape";

        var result = await RunAsAsync("admin", BuildJobRecord(parameters), new RecordingJobExecutionContext("import-geometry-column"));

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Contain("geometryColumn must be 'geometry'");
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT to_regclass(@table) IS NULL", connection);
        command.Parameters.AddWithValue(
            "table", $"{QuoteIdentifier(_operationalSchema)}.{QuoteIdentifier(ImportedTableNames.Current(_tableName))}");
        (await command.ExecuteScalarAsync()).Should().Be(true);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ReplacementRowsThePublishedLayerCannotServe_KeepsTheRowsAlreadyInTheTable()
    {
        await StagePolygonAsync("Earlier", "[[0,0],[1,0],[1,1],[0,0]]");
        var first = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-antipodal-first"));
        first.Status.Should().Be(ExecutionJobStatus.Succeeded, first.ErrorMessage);

        await AssertPoleToPoleReplacementIsRefusedAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ReplacementRowsNoLayerCouldServe_KeepsTheRowsAlreadyInTheTable()
    {
        await StagePolygonAsync("Earlier", PoleToPoleRing);
        (await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-antipodal-first")))
            .Status.Should().Be(ExecutionJobStatus.Failed);

        await AssertPoleToPoleReplacementIsRefusedAsync();
    }

    private async Task AssertPoleToPoleReplacementIsRefusedAsync()
    {
        await StagePolygonAsync("Later", PoleToPoleRing);

        var replacement = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-antipodal-second"));

        replacement.Status.Should().Be(ExecutionJobStatus.Failed);
        (await ReadImportedNamesAsync()).Should().Equal("Earlier");
        replacement.ErrorMessage.Should().Contain("180 degrees apart");
    }

    private const string PoleToPoleRing = "[[-180,-90],[180,-90],[180,90],[-180,90],[-180,-90]]";

    private Task StagePolygonAsync(string name, string ring) => File.WriteAllTextAsync(_stagedFilePath, $$$"""
        {"type":"FeatureCollection","features":[
        {"type":"Feature","geometry":{"type":"Polygon","coordinates":[{{{ring}}}]},"properties":{"name":"{{{name}}}"}}]}
        """);

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ReplacingATableNoLayerReads_PublishesTheNewRows()
    {
        await StageMixedGeometrySourceAsync("Earlier point", "Earlier line");
        (await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-unpublished-first")))
            .Status.Should().Be(ExecutionJobStatus.Failed, "one layer cannot serve several geometry types");
        await StageReplacementSourceAsync();

        var second = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("import-unpublished-second"));

        second.Status.Should().Be(ExecutionJobStatus.Succeeded, second.ErrorMessage);
        (await ReadImportedNamesAsync()).Should().Equal("Delta");
        (await ReadPublishedLayerIdAsync()).Should().BeGreaterThanOrEqualTo(0);
    }

    private Task StageMixedGeometrySourceAsync(string pointName, string lineName) => File.WriteAllTextAsync(_stagedFilePath, $$$"""
        {"type":"FeatureCollection","features":[
        {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"name":"{{{pointName}}}"}},
        {"type":"Feature","geometry":{"type":"LineString","coordinates":[[10,20],[11,21]]},"properties":{"name":"{{{lineName}}}"}}]}
        """);

    private static string InputKey(string input) => $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.{input}";

    private Task StageReplacementSourceAsync() => File.WriteAllTextAsync(_stagedFilePath, """
        {"type":"FeatureCollection","features":[
        {"type":"Feature","geometry":{"type":"Point","coordinates":[10,20]},"properties":{"id":9,"name":"Delta"}}]}
        """);

    private async Task<string[]> ReadImportedNamesAsync()
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT COALESCE(array_agg(properties ->> 'name' ORDER BY id), ARRAY[]::text[]) FROM {QuoteIdentifier(_operationalSchema)}.{QuoteIdentifier(ImportedTableNames.Current(_tableName))}",
            connection);
        return (string[])(await command.ExecuteScalarAsync())!;
    }

    private Task<JobExecutionResult> RunAsAsync(string role, ExecutionJobRecord job, IJobExecutionContext context)
        => RunAsAsync(SubmitterOf(role, tenantId: null), job, context);

    private static JobSecurityContext SubmitterOf(string role, string? tenantId) => new(
        PrincipalId: $"import-{role}",
        TenantId: tenantId,
        Claims: [new JobSecurityClaim(ClaimTypes.Role, role)]);

    private async Task<JobExecutionResult> RunAsAsync(JobSecurityContext submitter, ExecutionJobRecord job, IJobExecutionContext context)
    {
        using var scope = JobSecurityScope.Begin(submitter);
        return await _fixture.Services.GetRequiredService<ImportDatasetJobExecutor>()
            .ExecuteAsync(job, context, CancellationToken.None);
    }

    private ExecutionJobRecord BuildJobRecord(Dictionary<string, string>? parameters = null) =>
        new()
        {
            OperationId = "op-import-dataset",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:import.dataset",
                Parameters = parameters ?? BuildBaseParameters()
            }
        };

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ProjectedSourceWithoutTarget_KeepsSourceCoordinateSystem()
    {
        await WriteProjectedSourceAsync();
        var parameters = BuildBaseParameters();
        parameters.Remove($"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.targetSrid");

        var result = await RunAsAsync("admin", BuildJobRecord(parameters), new RecordingJobExecutionContext("projected-import-kept"));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        var stored = await ReadPublishedGeometryAsync();
        stored.LayerSrid.Should().Be(2193, "an import without a target keeps the source coordinate system");
        stored.GeometrySrid.Should().Be(2193);
        stored.X.Should().BeApproximately(1740000, 0.001, "keeping the source system must not transform coordinates");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/processes/{processId}/execution")]
    public async Task ExecuteAsync_ProjectedSourceWithExplicitTarget_ReprojectsCoordinates()
    {
        await WriteProjectedSourceAsync();

        var result = await RunAsAsync("admin", BuildJobRecord(), new RecordingJobExecutionContext("projected-import-reprojected"));

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        var stored = await ReadPublishedGeometryAsync();
        stored.LayerSrid.Should().Be(4326, "an explicit target reprojects the import");
        stored.GeometrySrid.Should().Be(4326);
        stored.X.Should().BeInRange(166, 179, "the coordinates must be transformed to longitude, not only relabelled");
    }

    private Task WriteProjectedSourceAsync() => File.WriteAllTextAsync(_stagedFilePath,
        "{\"type\":\"FeatureCollection\",\"crs\":{\"type\":\"name\",\"properties\":{\"name\":\"EPSG:2193\"}},\"features\":[{\"type\":\"Feature\",\"geometry\":{\"type\":\"Point\",\"coordinates\":[1740000,5420000]},\"properties\":{\"name\":\"Projected\"}}]}");

    private async Task<(int LayerSrid, int GeometrySrid, double X)> ReadPublishedGeometryAsync()
    {
        var layerId = await ReadPublishedLayerIdAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        string schema;
        string table;
        int layerSrid;
        await using (var layerCommand = new NpgsqlCommand("SELECT table_schema, table_name, srid FROM honua.layers WHERE layer_id = @layerId", connection))
        {
            layerCommand.Parameters.AddWithValue("layerId", layerId);
            await using var reader = await layerCommand.ExecuteReaderAsync();
            (await reader.ReadAsync()).Should().BeTrue("the import must publish a layer");
            schema = reader.GetString(0);
            table = reader.GetString(1);
            layerSrid = reader.GetInt32(2);
        }

        using var builder = new NpgsqlCommandBuilder();
        var quoted = $"{builder.QuoteIdentifier(schema)}.{builder.QuoteIdentifier(table)}";
        await using var geometryCommand = new NpgsqlCommand($"SELECT ST_SRID(geometry), ST_X(geometry) FROM {quoted} LIMIT 1", connection);
        await using var geometryReader = await geometryCommand.ExecuteReaderAsync();
        (await geometryReader.ReadAsync()).Should().BeTrue("the imported table must hold the source feature");
        return (layerSrid, geometryReader.GetInt32(0), geometryReader.GetDouble(1));
    }

    private Dictionary<string, string> BuildBaseParameters()
    {
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = ImportDatasetJobExecutor.HandledProcessId,
            ["protocolProcessId"] = ImportDatasetJobExecutor.HandledProcessId,
            [prefix + "connection"] = _connectionId.ToString(),
            [prefix + "sourcePath"] = _stagedFilePath,
            [prefix + "fileName"] = "import_dataset.geojson",
            [prefix + "tableName"] = _tableName,
            [prefix + "layerName"] = $"Layer {_tableName}",
            [prefix + "serviceName"] = _serviceName,
            [prefix + "targetSchema"] = _operationalSchema,
            [prefix + "targetSrid"] = "4326"
        };
    }

    // Path.Combine args are a temp-dir root plus a literal relative folder name; no rooted-segment risk.
    private static readonly string StagingDirectory =
        Path.Join(Path.GetTempPath(), "honua-import-staging");

    private static string StageGeoJsonSource()
    {
        var geoJson = JsonSerializer.Serialize(new
        {
            type = "FeatureCollection",
            features = new object[]
            {
                Feature(1, "Alpha", -122.4194, 37.7749),
                Feature(2, "Bravo", -122.2711, 37.8044),
                Feature(3, "Charlie", -122.0838, 37.3861)
            }
        });

        // files must be placed under the configured staging root.
        Directory.CreateDirectory(StagingDirectory);
        // Path.Combine args are a staging root plus a generated relative file name; no rooted-segment risk.
        var path = Path.Join(StagingDirectory, $"import_dataset_{Guid.NewGuid():N}.geojson");
        File.WriteAllText(path, geoJson, Encoding.UTF8);
        return path;

        static object Feature(int id, string name, double x, double y) => new
        {
            type = "Feature",
            geometry = new { type = "Point", coordinates = new[] { x, y } },
            properties = new { id, name }
        };
    }

    private async Task AssertImportedTableHasRowsAsync()
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(*)
            FROM information_schema.tables AS imported
            JOIN honua.layers AS layer
              ON layer.table_schema = imported.table_schema
             AND layer.table_name = imported.table_name
            JOIN honua.service_layers AS service_layer
              ON service_layer.layer_id = layer.layer_id
            WHERE service_layer.service_name = @serviceName;
            """;
        command.Parameters.AddWithValue("serviceName", _serviceName);
        var tableExists = Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) > 0;
        tableExists.Should().BeTrue("the import step must create and publish its physical imported table");
    }

    private async Task<int> ReadPublishedLayerIdAsync()
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT layer.layer_id
            FROM honua.layers AS layer
            JOIN honua.service_layers AS service_layer
              ON service_layer.layer_id = layer.layer_id
            WHERE service_layer.service_name = @serviceName
            ORDER BY layer.layer_id DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("serviceName", _serviceName);
        var scalar = await command.ExecuteScalarAsync();
        return scalar is null or DBNull ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private async Task<string[]> PublishedFieldNamesAsync(int layerId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT array_agg(field_name::text) FROM honua.layer_fields WHERE layer_id = @layerId", connection);
        command.Parameters.AddWithValue("layerId", layerId);
        return (string[])(await command.ExecuteScalarAsync())!;
    }

    private async Task<bool> LayerHasExtentAsync(int layerId)
    {
        await using var connection = new NpgsqlConnection(_fixture.Postgres.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT extent IS NOT NULL FROM honua.layers WHERE layer_id = @id;";
        command.Parameters.AddWithValue("id", layerId);
        var scalar = await command.ExecuteScalarAsync();
        return scalar is bool flag && flag;
    }

    private async Task CreateSecureConnectionAsync(string connectionString)
    {
        using var scope = _fixture.Services.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<ISecureConnectionRegistry>();
        var encryptionService = scope.ServiceProvider.GetRequiredService<IConnectionEncryptionService>();

        var builder = new NpgsqlConnectionStringBuilder(connectionString);

        // Raw publication connections resolve the owned canonical features table.
        // Catalog SQL qualifies honua explicitly; it must not enter an operational
        // connection's search path. Public supplies the PostGIS functions.
        builder.SearchPath = $"{_operationalSchema},public";

        connectionString = builder.ConnectionString;
        var connectionId = Guid.NewGuid();
        var encrypted = await encryptionService.EncryptConnectionStringAsync(connectionId, connectionString);
        var keyVersion = await encryptionService.GetCurrentKeyVersionAsync();
        var sslRequired = builder.SslMode is Npgsql.SslMode.Require or Npgsql.SslMode.VerifyCA or Npgsql.SslMode.VerifyFull;
        var sslMode = Enum.Parse<CoreSslMode>(builder.SslMode.ToString(), true);

        var connection = DataConnection.CreateWithEncryptedCredentials(
            name: $"import-dataset-{Guid.NewGuid():N}",
            host: builder.Host!,
            port: builder.Port,
            databaseName: builder.Database!,
            username: builder.Username!,
            encryptedConnectionString: encrypted,
            encryptionKeyVersion: keyVersion,
            createdBy: nameof(ImportDatasetJobExecutorTests),
            description: "Import dataset job integration test connection",
            sslRequired: sslRequired,
            sslMode: sslMode);
        connection.ConnectionId = connectionId;

        var created = await registry.CreateConnectionAsync(connection);
        _connectionId = created.ConnectionId;
    }

    private static string QuoteIdentifier(string identifier)
        => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private sealed class RecordingJobExecutionContext(string operationId) : IJobExecutionContext
    {
        public string OperationId { get; } = operationId;

        public List<(double? Percent, string? Phase)> Progress { get; } = [];

        public List<ExecutionLogEntry> Logs { get; } = [];

        public List<string> Artifacts { get; } = [];

        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default)
        {
            Progress.Add((percentComplete, phase));
            return Task.CompletedTask;
        }

        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default)
        {
            Logs.Add(entry);
            return Task.CompletedTask;
        }

        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default)
        {
            Artifacts.Add(artifactReference);
            return Task.CompletedTask;
        }
    }
}

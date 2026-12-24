// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Text;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.ControlPlane;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;
using Npgsql;
using Xunit;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

[Collection("Database")]
[Protocol(TestProtocols.Infrastructure)]
public sealed class ExternalPostgisSinkExecutorTests : IAsyncLifetime
{
    private const string DataUriPrefix = "data:application/geo+json;base64,";

    private readonly DatabaseFixtureAdapter _fixture;
    private string _schemaName = null!;

    public ExternalPostgisSinkExecutorTests(DatabaseFixtureAdapter fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _schemaName = await _fixture.CreateIsolatedSchemaAsync(nameof(ExternalPostgisSinkExecutorTests));
    }

    public async Task DisposeAsync()
    {
        await _fixture.DropSchemaAsync(_schemaName);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_CancellationAtCommittedPublication_PreservesDestinationReceipt()
    {
        using var cancellation = new CancellationTokenSource();
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var context = Substitute.For<IJobExecutionContext>();
        string? receipt = null;
        context.When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                // Inject request cancellation at publication, after the destination commit.
                cancellation.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                receipt = call.Arg<string>();
            });
        context.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                cancellation.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                receipt = call.Arg<string>();
            });
        var input = BuildInputUri(new Feature(
            new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(1, 2)),
            new AttributesTable()));
        var job = Record(("input", input), ("connectionName", "external-target"),
            ("schema", _schemaName), ("table", "cancelled_publication"), ("targetSrid", "4326"),
            ("batchId", "committed-external-batch"));

        JobExecutionResult? result = null;
        var error = await Xunit.Record.ExceptionAsync(async () =>
        {
            result = await executor.ExecuteAsync(job, context, cancellation.Token);
        });

        Assert.True(cancellation.IsCancellationRequested);
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var count = new NpgsqlCommand($"SELECT COUNT(*) FROM \"{_schemaName}\".cancelled_publication", connection);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal(ExecutionJobStatus.Succeeded, result!.Status);
        Assert.NotNull(receipt);
        using var json = System.Text.Json.JsonDocument.Parse(Encoding.UTF8.GetString(
            Convert.FromBase64String(receipt![(receipt.IndexOf(',') + 1)..])));
        Assert.Equal("committed-external-batch", json.RootElement.GetProperty("batchId").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("featuresWritten").GetInt64());
        Assert.True(json.RootElement.GetProperty("committed").GetBoolean());
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_TargetSridDiffersFromInput_StoresTransformedCoordinates()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var input = BuildInputUri(new Feature(
            new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(13.405, 52.52)),
            new AttributesTable { { "name", "berlin" } }));

        var result = await executor.ExecuteAsync(
            Record(("input", input), ("connectionName", "external-target"), ("schema", _schemaName),
                ("table", "mercator_out"), ("targetSrid", "3857")),
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);

        Assert.True(result.Status == ExecutionJobStatus.Succeeded, result.ErrorMessage ?? "no error message");
        const double earthRadius = 6378137.0;
        var expectedX = earthRadius * 13.405 * Math.PI / 180.0;
        var expectedY = earthRadius * Math.Log(Math.Tan(Math.PI / 4.0 + 52.52 * Math.PI / 360.0));
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var read = new NpgsqlCommand(
            $"SELECT ST_X(geom), ST_Y(geom), ST_SRID(geom) FROM \"{_schemaName}\".mercator_out", connection);
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expectedX, reader.GetDouble(0), 0.01);
        Assert.Equal(expectedY, reader.GetDouble(1), 0.01);
        Assert.Equal(3857, reader.GetInt32(2));
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /geospatial.v1.ProcessService/ExecutePlan")]
    public async Task ExecuteAsync_ServerOwnedTargetTable_RefusesAsInvalidInputBeforeWriting()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var serverOwnedTables = Substitute.For<IServerOwnedTableCheck>();
        serverOwnedTables
            .IsServerOwnedAsync(
                Arg.Is<DbConnection>(connection => connection.State == ConnectionState.Open),
                new DatabaseTableName(_schemaName, "owned_out"),
                Arg.Any<CancellationToken>())
            .Returns(true);
        using var services = new ServiceCollection()
            .AddSingleton(resolver)
            .AddSingleton(serverOwnedTables)
            .BuildServiceProvider();
        var executor = new ExternalPostgisSinkExecutor(
            Options(), services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ExternalPostgisSinkExecutor>.Instance);
        var input = BuildInputUri(new Feature(
            new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(1, 2)), new AttributesTable()));

        var result = await executor.ExecuteAsync(
            Record(("input", input), ("connectionName", "external-target"), ("schema", _schemaName),
                ("table", "owned_out"), ("targetSrid", "4326")),
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);

        Assert.False(result.IsRetryable);
        Assert.Contains($"'{_schemaName}.owned_out' is a server-owned table", result.ErrorMessage, StringComparison.Ordinal);
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var exists = new NpgsqlCommand($"SELECT to_regclass('\"{_schemaName}\".owned_out') IS NULL", connection);
        Assert.Equal(true, await exists.ExecuteScalarAsync());
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_IdempotentBatches_PreserveAllRowsAcrossReplayWithDifferentBatchSize()
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var create = new NpgsqlCommand($"""
            CREATE TABLE "{_schemaName}".idempotent_output (
                id BIGSERIAL PRIMARY KEY,
                geom geometry(Geometry, 4326),
                attributes JSONB NOT NULL,
                row_key TEXT NOT NULL,
                CONSTRAINT unique_row_key UNIQUE (row_key)
            )
            """, connection);
        await create.ExecuteNonQueryAsync();
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var input = BuildInputUri(
            new Feature(factory.CreatePoint(new Coordinate(1, 2)), new AttributesTable()),
            new Feature(null, new AttributesTable()),
            new Feature(factory.CreatePoint(new Coordinate(3, 4)), new AttributesTable()),
            new Feature(factory.CreatePoint(new Coordinate(5, 6)), new AttributesTable()));

        foreach (var batchSize in new[] { "1", "2" })
        {
            var result = await executor.ExecuteAsync(Record(
                ("input", input), ("connectionName", "external-target"),
                ("schema", _schemaName), ("table", "idempotent_output"),
                ("targetSrid", "4326"), ("batchSize", batchSize),
                ("idempotencyColumn", "row_key"), ("idempotencyConstraint", "unique_row_key"),
                ("idempotencyKey", "same-logical-write")),
                Substitute.For<IJobExecutionContext>(), CancellationToken.None);
            Assert.True(result.Status == ExecutionJobStatus.Succeeded, result.ErrorMessage ?? "no error message");
            await using var rows = new NpgsqlCommand($"SELECT row_key FROM \"{_schemaName}\".idempotent_output ORDER BY row_key", connection);
            await using var reader = await rows.ExecuteReaderAsync();
            var keys = new List<string>();
            while (await reader.ReadAsync())
            {
                keys.Add(reader.GetString(0));
            }
            Assert.Equal(new[] { "same-logical-write:0", "same-logical-write:1", "same-logical-write:2" }, keys);
        }
    }

    [Fact]
    public async Task ExecuteAsync_CreatesTableAndInsertsFeaturesWithBatchTag()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver
            .ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var input = BuildInputUri(
            new Feature(factory.CreatePoint(new Coordinate(13.405, 52.52)), new AttributesTable { { "name", "berlin" } }),
            new Feature(factory.CreatePoint(new Coordinate(-122.4, 37.6)), new AttributesTable { { "name", "sf" } }),
            new Feature(null, new AttributesTable { { "name", "no-geom" } }));

        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns("op-ext");
        string? publishedUri = null;
        context
            .When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.ArgAt<string>(0));

        context.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => publishedUri = call.Arg<string>());

        var record = Record(
            ("input", input),
            ("connectionName", "external-target"),
            ("schema", _schemaName),
            ("table", "external_out"),
            ("targetSrid", "4326"),
            ("batchId", "batch-ext-1"));

        var result = await executor.ExecuteAsync(record, context, CancellationToken.None);

        Assert.True(
            result.Status == ExecutionJobStatus.Succeeded,
            result.ErrorMessage ?? "External PostGIS sink executor failed without an error message.");
        Assert.NotNull(publishedUri);

        await using var connection = await _fixture.DataSource.OpenConnectionAsync();

        await using var countCommand = new NpgsqlCommand(
            $"SELECT COUNT(*) FROM \"{_schemaName}\".external_out", connection);
        Assert.Equal(2L, (long)(await countCommand.ExecuteScalarAsync())!);

        await using var batchCommand = new NpgsqlCommand(
            $"SELECT COUNT(*) FROM \"{_schemaName}\".external_out " +
            "WHERE attributes->>'__pipeline_batch_id' = 'batch-ext-1'", connection);
        Assert.Equal(2L, (long)(await batchCommand.ExecuteScalarAsync())!);

        await using var sridCommand = new NpgsqlCommand(
            $"SELECT DISTINCT ST_SRID(geom) FROM \"{_schemaName}\".external_out", connection);
        Assert.Equal(4326, (int)(await sridCommand.ExecuteScalarAsync())!);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_ThreeDimensionalGeometry_PreservesZInDatabase()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var pointZ = new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new CoordinateZ(13.405, 52.52, 42.5));
        var inputPayload = FeatureCollectionArtifact.WriteFeatureCollection(
            [new Feature(pointZ, new AttributesTable { { "name", "elevated" } })], "source.test");
        var input = FeatureCollectionArtifact.BuildDataUri(inputPayload);

        var result = await executor.ExecuteAsync(
            Record(("input", input), ("connectionName", "external-target"), ("schema", _schemaName),
                ("table", "external_z_out"), ("targetSrid", "4326")),
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);

        Assert.True(result.Status == ExecutionJobStatus.Succeeded, result.ErrorMessage ?? "no error message");
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var read = new NpgsqlCommand(
            $"SELECT ST_Zmflag(geom), ST_Z(geom) FROM \"{_schemaName}\".external_z_out", connection);
        await using var reader = await read.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(2, reader.GetInt16(0));
        Assert.Equal(42.5, reader.GetDouble(1), 1e-6);
    }

    [IntegrationTheory]
    [InlineData("Point", "POINT(1 2)")]
    [InlineData("PointZ", "POINT Z (1 2 9)")]
    [InlineData("PointM", "POINT M (1 2 0)")]
    [InlineData("PointZM", "POINT ZM (1 2 9 0)")]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_ExistingTableOfAnotherDimension_StoresGeometryInTheColumnsDimension(
        string columnType, string expected)
    {
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using (var create = new NpgsqlCommand(
            $"CREATE TABLE \"{_schemaName}\".typed_out (id bigserial PRIMARY KEY, geom geometry({columnType}, 4326), attributes jsonb NOT NULL)", connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        var result = await RunSinkAsync(
            FeatureCollectionArtifact.BuildDataUri(FeatureCollectionArtifact.WriteFeatureCollection(
                [new Feature(new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new CoordinateZ(1, 2, 9)), new AttributesTable())],
                "source.test")),
            Substitute.For<IJobExecutionContext>(), ("table", "typed_out"));

        Assert.True(result.Status == ExecutionJobStatus.Succeeded, result.ErrorMessage ?? "no error message");
        await using var read = new NpgsqlCommand($"SELECT ST_AsText(geom) FROM \"{_schemaName}\".typed_out", connection);
        Assert.Equal(expected, await read.ExecuteScalarAsync());
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_BatchIdReusedForDifferentFeatures_ReportsThatNothingWasWritten()
    {
        var receipts = new List<System.Text.Json.JsonElement>();
        var context = Substitute.For<IJobExecutionContext>();
        context.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                var receipt = call.Arg<string>();
                using var json = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(receipt[(receipt.IndexOf(',') + 1)..]));
                receipts.Add(json.RootElement.Clone());
            });
        (string, string)[] target = [("table", "nightly_out"), ("batchId", "nightly")];
        var factory = new GeometryFactory(new PrecisionModel(), 4326);

        var first = await RunSinkAsync(
            BuildInputUri(new Feature(factory.CreatePoint(new Coordinate(1, 2)), new AttributesTable())), context, target);
        var second = await RunSinkAsync(
            BuildInputUri(
                new Feature(factory.CreatePoint(new Coordinate(3, 4)), new AttributesTable()),
                new Feature(factory.CreatePoint(new Coordinate(5, 6)), new AttributesTable())),
            context, target);

        Assert.Empty(first.Warnings);
        Assert.False(receipts[0].TryGetProperty("replayed", out _));
        Assert.Contains("wrote nothing", Assert.Single(second.Warnings), StringComparison.Ordinal);
        Assert.True(receipts[1].GetProperty("replayed").GetBoolean());
        Assert.Equal(1, receipts[1].GetProperty("featuresWritten").GetInt64());
    }

    private Task<JobExecutionResult> RunSinkAsync(
        string input, IJobExecutionContext context, params (string Name, string Value)[] target)
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        return new ExternalPostgisSinkExecutor(Options(), resolver).ExecuteAsync(
            Record([("input", input), ("connectionName", "external-target"), ("schema", _schemaName), ("targetSrid", "4326"), .. target]),
            context, CancellationToken.None);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_ReplayedBatchIdWithoutIdempotencyColumn_DoesNotDuplicateRows()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var input = BuildInputUri(new Feature(
            new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(1, 2)),
            new AttributesTable { { "name", "once" } }));
        var job = Record(("input", input), ("connectionName", "external-target"), ("schema", _schemaName),
            ("table", "external_replay_out"), ("targetSrid", "4326"), ("batchId", "replay-batch-1"));

        var first = await executor.ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None);
        var second = await executor.ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Succeeded, first.Status);
        Assert.Equal(ExecutionJobStatus.Succeeded, second.Status);
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var count = new NpgsqlCommand($"SELECT COUNT(*) FROM \"{_schemaName}\".external_replay_out", connection);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ExecuteAsync_ConcurrentSameBatchId_InsertsRowsOnce()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var input = BuildInputUri(new Feature(
            new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(1, 2)),
            new AttributesTable { { "name", "concurrent" } }));
        var job = Record(("input", input), ("connectionName", "external-target"), ("schema", _schemaName),
            ("table", "external_concurrent_out"), ("targetSrid", "4326"), ("batchId", "concurrent-batch-1"));

        var results = await Task.WhenAll(
            executor.ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None),
            executor.ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None));

        Assert.All(results, r => Assert.True(r.Status == ExecutionJobStatus.Succeeded, r.ErrorMessage ?? "no error message"));
        await using var connection = await _fixture.DataSource.OpenConnectionAsync();
        await using var count = new NpgsqlCommand($"SELECT COUNT(*) FROM \"{_schemaName}\".external_concurrent_out", connection);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task ExecuteAsync_WithInlineConnectionString_FailsBeforeOpeningConnection()
    {
        var resolver = Substitute.For<ISecureConnectionResolver>();
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var input = BuildInputUri(
            new Feature(factory.CreatePoint(new Coordinate(13.405, 52.52)), new AttributesTable { { "name", "berlin" } }));

        var result = await executor.ExecuteAsync(
            Record(
                ("input", input),
                ("connectionString", _fixture.ConnectionString),
                ("schema", _schemaName),
                ("table", "external_out"),
                ("targetSrid", "4326")),
            Substitute.For<IJobExecutionContext>(),
            CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Failed, result.Status);
        Assert.Contains("connectionString is not accepted", result.ErrorMessage, StringComparison.Ordinal);
        _ = resolver
            .DidNotReceiveWithAnyArgs()
            .ResolveConnectionStringAsync(default(string)!, default);
        _ = resolver
            .DidNotReceiveWithAnyArgs()
            .ResolveConnectionStringAsync(default(Guid), default);
    }

    [Fact]
    public async Task ExecuteAsync_MidBatchFailure_RollsBackAllPreviouslyInsertedRows()
    {
        // Wrap both batches in one transaction so a constraint violation in the second
        // batch rolls back the first batch as well.
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver
            .ResolveConnectionStringAsync("external-target", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(_fixture.ConnectionString));
        var executor = new ExternalPostgisSinkExecutor(Options(), resolver);
        var factory = new GeometryFactory(new PrecisionModel(), 4326);

        // Manually create the target table with a CHECK constraint that rejects 'reject_me'.
        // CREATE TABLE IF NOT EXISTS in EnsureTableAsync will skip recreation because the table
        // already exists, so the constraint is preserved for the duration of this test.
        await using var setupConnection = await _fixture.DataSource.OpenConnectionAsync();
        await using var setupCmd = new NpgsqlCommand(
            $"""
            CREATE TABLE IF NOT EXISTS "{_schemaName}".partial_test (
                id         BIGSERIAL PRIMARY KEY,
                geom       geometry(Geometry, 4326),
                attributes JSONB NOT NULL,
                CONSTRAINT reject_me_constraint CHECK (attributes->>'name' != 'reject_me')
            );
            """,
            setupConnection);
        await setupCmd.ExecuteNonQueryAsync();

        var input = BuildInputUri(
            new Feature(factory.CreatePoint(new Coordinate(0, 0)), new AttributesTable { { "name", "first_feature" } }),
            new Feature(factory.CreatePoint(new Coordinate(1, 1)), new AttributesTable { { "name", "reject_me" } }));

        var record = Record(
            ("input", input),
            ("connectionName", "external-target"),
            ("schema", _schemaName),
            ("table", "partial_test"),
            ("targetSrid", "4326"),
            ("batchId", "batch-rollback-test"),
            ("batchSize", "1"));  // batchSize=1 so each feature is a separate batch

        var result = await executor.ExecuteAsync(record, Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        Assert.Equal(ExecutionJobStatus.Failed, result.Status);

        // The second batch fails; the transaction must roll back both batches, leaving zero rows.
        await using var countConnection = await _fixture.DataSource.OpenConnectionAsync();
        await using var countCmd = new NpgsqlCommand(
            $"SELECT COUNT(*) FROM \"{_schemaName}\".partial_test", countConnection);
        var count = (long)(await countCmd.ExecuteScalarAsync())!;
        Assert.Equal(0L, count);
    }

    private static IOptionsMonitor<GeoprocessingExecutorOptions> Options()
    {
        var options = new GeoprocessingExecutorOptions
        {
            MaxArtifactBytes = 50L * 1024L * 1024L,
            ResultRetention = TimeSpan.FromDays(7)
        };
        var monitor = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        monitor.CurrentValue.Returns(options);
        return monitor;
    }

    private static string BuildInputUri(params IFeature[] features)
    {
        var collection = new FeatureCollection();
        foreach (var feature in features)
        {
            collection.Add(feature);
        }

        var json = new GeoJsonWriter().Write(collection);
        return DataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    private static ExecutionJobRecord Record(params (string Name, string Value)[] inputs)
    {
        const string processId = ExternalPostgisSinkExecutor.HandledProcessId;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = processId,
            ["protocolProcessId"] = processId,
        };

        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        foreach (var (name, value) in inputs)
        {
            parameters[prefix + name] = value;
        }

        return new ExecutionJobRecord
        {
            OperationId = "op-ext",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters
            }
        };
    }
}

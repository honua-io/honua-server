// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Server.Startup;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;
using Testcontainers.PostgreSql;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class CopyFeaturesExecutionProofTests
{
    private const string ClientCompatPostgisImage = PostgresFixture.DefaultImage;

    [IntegrationTheory]
    [Protocol(TestProtocols.Infrastructure)]
    [Operation(Operations.ContractTesting)]
    [InlineData("postgres", null)]
    [InlineData("honua", "honua")]
    public async Task CopyFeatures_ClientCompatSharedFeaturesLayer_CopiesRowsAndPreservesSchema(
        string username, string? configuredSchema)
    {
        await using var container = CreateCompatPostgresContainer(username);
        await container.StartAsync();

        var connectionString = await MigrateAndSeedClientCompatAsync(container.GetConnectionString(), configuredSchema);
        await using var baseFactory = MigratedPostgresTestHost.CreateLicensed(connectionString);
        await using var configuredFactory = configuredSchema is null
            ? null
            : baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Schema"] = configuredSchema })));
        var factory = configuredFactory ?? baseFactory;

        using var scope = factory.Services.CreateScope();
        var copied = await scope.ServiceProvider.GetRequiredService<IFeatureLayerCopyService>().CopyAsync(
            sourceLayerId: 0,
            targetLayerName: "Compat copy " + Guid.NewGuid().ToString("N"),
            query: new FeatureQuery { IncludeZ = true, IncludeM = true },
            operationId: Guid.NewGuid().ToString("N"),
            maxBytes: 10_000_000,
            cancellationToken: CancellationToken.None);

        copied.LayerId.Should().NotBe(0);
        copied.FeatureCount.Should().Be(10);
        copied.Srid.Should().Be(4326);

        var targetId = await ExecuteCompatCopyJobAsync(factory.Services);
        await AssertCopiedCompatRowsAsync(scope.ServiceProvider, targetId);
    }

    private static PostgreSqlContainer CreateCompatPostgresContainer(string username)
        => new PostgreSqlBuilder()
            .WithImage(ClientCompatPostgisImage)
            .WithDatabase("honua_copy_compat")
            .WithUsername(username)
            .WithPassword("compat_password")
            .WithEnvironment("POSTGIS_GDAL_ENABLED_DRIVERS", "ENABLE_ALL")
            .Build();

    private static async Task<string> MigrateAndSeedClientCompatAsync(string rawConnectionString, string? configuredSchema)
    {
        var connectionString = new NpgsqlConnectionStringBuilder(rawConnectionString)
        {
            Timeout = 60,
            CommandTimeout = 180
        }.ToString();

        await ExecuteSqlAsync(connectionString,
            "CREATE EXTENSION IF NOT EXISTS postgis; CREATE EXTENSION IF NOT EXISTS postgis_raster;");

        var configuration = configuredSchema is null
            ? null
            : new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Database:Schema"] = configuredSchema }).Build();
        var runner = new PostgresDatabaseMigrationRunner(
            new PostgresCoreSchemaGuard(ServerCoreSchemaMigrations.Manifest, configuration),
            ServerCoreSchemaMigrations.Manifest,
            configuration: configuration);
        var migration = await runner.RunMigrationsAsync(connectionString, typeof(Program).Assembly);
        migration.Successful.Should().BeTrue(migration.ErrorMessage);

        var seedSql = await File.ReadAllTextAsync(RepositoryPaths.Resolve("tests", "seed", "client-compat-v1.sql"));
        await ExecuteSqlAsync(connectionString, seedSql);
        return connectionString;
    }

    private static async Task<int> ExecuteCompatCopyJobAsync(IServiceProvider services)
    {
        var executor = services.GetRequiredService<CopyFeaturesExecutor>();
        var operationId = Guid.NewGuid().ToString("N");
        var job = new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:data-management.copy-features",
                Parameters = new Dictionary<string, string>
                {
                    ["protocolProcessId"] = CopyFeaturesExecutor.HandledProcessId,
                    [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = CopyFeaturesExecutor.HandledProcessId,
                    [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.sourceLayerId"] = "0",
                    [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.targetLayerName"] = "Compat exec " + operationId
                }
            }
        };

        var artifacts = new List<string>();
        var context = Substitute.For<IJobExecutionContext>();
        context.When(c => c.RecordCommittedEffectAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(c => artifacts.Add(c.ArgAt<string>(0)));

        var result = await executor.ExecuteAsync(job, context, CancellationToken.None);
        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        artifacts.Should().ContainSingle();
        using var receipt = JsonDocument.Parse(Convert.FromBase64String(artifacts[0][(artifacts[0].IndexOf(',') + 1)..]));
        receipt.RootElement.GetProperty("featureCount").GetInt64().Should().Be(10);
        return receipt.RootElement.GetProperty("layerId").GetInt32();
    }

    private static async Task AssertCopiedCompatRowsAsync(IServiceProvider services, int targetId)
    {
        var snapshot = await services.GetRequiredService<IMetadataV2GraphProvider>().GetCurrentAsync();
        var target = snapshot.Index.ResourcesByStorageLayerId[targetId];
        var publication = snapshot.Graph.Publications.First(p => p.ResourceId == target.Metadata.Id && snapshot.IsRoutable(p));
        var reader = await services.GetRequiredService<FeatureProviderQueryRouter>().ResolveReaderAsync(
            snapshot, snapshot.Index.ServicesById[publication.ServiceId], target, publication, targetId, FeatureProviderReadOperation.Query);
        var rows = (await reader.QueryAsync(targetId, new FeatureQuery { IncludeZ = true, IncludeM = true })).Items;
        rows.Should().HaveCount(10);
        rows.Select(r => r.Attributes["name"]).Should().Contain(["alpha", "beta", "lambda"]);
    }

    private static async Task ExecuteSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

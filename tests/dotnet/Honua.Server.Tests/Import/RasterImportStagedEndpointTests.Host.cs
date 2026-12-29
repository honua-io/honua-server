// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Globalization;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.Raster;
using Honua.Db.Postgres.Features.StagedUploads;
using Honua.Geoprocessing;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Features.StagedUploads;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Import;

public sealed partial class RasterImportStagedEndpointTests
{
    private sealed class StagedRasterHost : IAsyncLifetime
    {
        private readonly string _adminPassword;
        private readonly string _stagingDir;
        private readonly LocalCloudRangeReader _stubCloudReader = new();
        private readonly List<int> _createdLayerIds = [];
        private readonly WebAppFixture _fixture;

        public StagedRasterHost(string adminPassword)
        {
            _adminPassword = adminPassword;
            _stagingDir = Path.Join(Path.GetTempPath(), $"honua-staged-raster-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_stagingDir);
            var config = BuildStagingConfiguration(_stagingDir);
            _fixture = BuildWebAppFixture(config, adminPassword, _stubCloudReader);
        }

        private static Dictionary<string, string?> BuildStagingConfiguration(string stagingDir)
        {
            var stagingOpts = GeoprocessingOutputStoreTestHelper.Attest(new GeoprocessingOutputStagingOptions
            {
                Enabled = true,
                LocalRootPath = stagingDir,
                SweepGrace = TimeSpan.Zero,
                OrphanRetention = TimeSpan.Zero,
            });
            var config = GeoprocessingOutputStoreTestHelper.Configuration(stagingOpts);
            config["Geoprocessing:OutputStaging:SweepGrace"] = "00:00:00";
            config["Geoprocessing:OutputStaging:OrphanRetention"] = "00:00:00";
            config["StagedUploads:PartBytes"] = (4 * 1024 * 1024).ToString(CultureInfo.InvariantCulture);
            config["StagedUploads:MaxFileBytes"] = (128L * 1024 * 1024).ToString(CultureInfo.InvariantCulture);
            config["StagedUploads:MaxStagedBytes"] = (512L * 1024 * 1024).ToString(CultureInfo.InvariantCulture);
            return config;
        }

        private static WebAppFixture BuildWebAppFixture(
            Dictionary<string, string?> config,
            string adminPassword,
            LocalCloudRangeReader stubCloudReader)
            => new WebAppFixture()
                .WithProductionJobSubstrate()
                .ConfigureWebHost(builder =>
                {
                    builder.UseSetting("HONUA_DEV_AUTH", "false");
                    builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
                    foreach (var (k, v) in config) builder.UseSetting(k, v);
                })
                .OverrideConfiguration(config)
                .ConfigureServices(services =>
                {
                    services.AddSingleton<ICloudRangeReader>(stubCloudReader);
                    foreach (var d in services.Where(static s =>
                        s.ServiceType == typeof(IHostedService)
                        && string.Equals(s.ImplementationType?.Name, "JobExecutionService", StringComparison.Ordinal)).ToList())
                    {
                        services.Remove(d);
                    }
                });

        public async Task InitializeAsync()
        {
            await _fixture.InitializeAsync();
            await _fixture.Postgres.DataSource.ClearJobSubstrateAsync();
        }

        public async Task DisposeAsync()
        {
            await CleanupCreatedLayersAsync();
            try { await _fixture.Postgres.DataSource.ClearJobSubstrateAsync(); } catch (Exception) { /* Best-effort cleanup. */ }
            await _fixture.DisposeAsync();
            try { if (Directory.Exists(_stagingDir)) Directory.Delete(_stagingDir, recursive: true); } catch (IOException) { /* Best-effort cleanup. */ }
        }

        private async Task CleanupCreatedLayersAsync()
        {
            if (_createdLayerIds.Count == 0) return;
            try
            {
                await using var scope = _fixture.Services.CreateAsyncScope();
                await using var conn = await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>().OpenConnectionAsync();
                foreach (var id in _createdLayerIds)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = "DELETE FROM honua.raster_data WHERE layer_id = @id; DELETE FROM honua.layers WHERE layer_id = @id;";
                    AddParam(cmd, "@id", id);
                    await cmd.ExecuteNonQueryAsync();
                }
            }
            catch (Exception)
            {
                // Best-effort test layer cleanup.
            }
        }

        public HttpClient CreateAdminClient() => CreateClient(_adminPassword);

        public HttpClient CreateClient(string apiKey)
            => _fixture.CreateClient(http => http.DefaultRequestHeaders.Add("X-API-Key", apiKey));

        public async Task<string> CreatePlatformAdminApiKeyAsync()
        {
            using var admin = CreateAdminClient();
            using var response = await admin.PostAsJsonAsync(
                "/api/v1/admin/api-keys",
                new CreateAdminApiKeyRequest
                {
                    Name = $"raster-admin-{Guid.NewGuid():N}",
                    Permissions = ["admin"],
                });
            await UploadSessionClient.ShouldSucceedAsync(response);
            return (await response.Content.ReadFromJsonAsync<ApiResponse<AdminApiKeySecretResponse>>())!.Data!.Key;
        }

        public async Task<(int LayerId, string ServiceName)> CreateRasterLayerAsync(string prefix)
        {
            var layerId = Random.Shared.Next(730_000, 799_000);
            var serviceName = $"{prefix}_{layerId}";
            await using var scope = _fixture.Services.CreateAsyncScope();
            await using var conn = await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>().OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO honua.layers (
                    layer_id, layer_name, table_schema, table_name, geometry_column, geometry_type, srid, enabled)
                VALUES (@id, @name, 'honua', @name, 'geometry', 'RASTER', 4326, TRUE)
                ON CONFLICT (layer_id) DO NOTHING
                """;
            AddParam(cmd, "@id", layerId);
            AddParam(cmd, "@name", serviceName);
            await cmd.ExecuteNonQueryAsync();
            _createdLayerIds.Add(layerId);

            var graph = BuildRasterLayerGraph(layerId, serviceName);
            var graphProvider = _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>();
            graphProvider.SetGraph(graph);
            if (!string.IsNullOrWhiteSpace(_fixture.CurrentSchema))
            {
                graphProvider.SetGraph(graph, schema: _fixture.CurrentSchema);
            }

            return (layerId, serviceName);
        }

        private static MetadataV2Graph BuildRasterLayerGraph(int layerId, string serviceName)
            => new TestMetadataV2GraphBuilder()
                .AddResource($"res-staged-{layerId}", serviceName, MetadataV2ObjectType.RasterDataset)
                .AddStorageBinding($"binding-staged-{layerId}", $"res-staged-{layerId}", "rasters", storageLayerId: layerId)
                .AddService(
                    $"svc-staged-{layerId}",
                    serviceName,
                    protocols: [ServiceProtocols.ImageServer, ServiceProtocols.Wms, ServiceProtocols.Wcs],
                    accessPolicy: new AccessPolicy { AllowAnonymous = true })
                .AddPublication(
                    $"pub-staged-{layerId}",
                    $"svc-staged-{layerId}",
                    $"res-staged-{layerId}",
                    layerIndex: layerId,
                    storageBindingId: $"binding-staged-{layerId}",
                    serviceLocalId: serviceName)
                .Build();

        private static void AddParam(DbCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            cmd.Parameters.Add(p);
        }

        public async Task SimulateWorkerNormalizeAndCompleteAsync(string jobId)
        {
            var jobStore = _fixture.Services.GetRequiredService<IExecutionJobStore>();
            var outputStore = _fixture.Services.GetRequiredService<IGeoprocessingOutputObjectStore>();
            var opts = _fixture.Services.GetRequiredService<IOptionsMonitor<GeoprocessingOutputStagingOptions>>().CurrentValue;
            var job = (await jobStore.GetAsync(jobId))!;
            var source = (StagedArtifactRasterSourceDescriptor)RasterSourceJson.Deserialize(
                job.Spec.Parameters["honua.geoprocessing.raster_source.source"]);
            var outputKey = GeoprocessingOutputObjectKeys.Build(opts.KeyPrefix, jobId, 1, StagedRasterImportConstants.OutputName, "normalized.cog.tif");

            RasterContentIdentity written;
            await using (var inputStream = (await outputStore.OpenReadAsync(source.ObjectKey!))!)
            {
                written = await outputStore.WriteAsync(outputKey, inputStream, "image/tiff");
            }

            var outputDescriptor = BuildNormalizedOutputDescriptor(jobId, outputStore, (source, written, outputKey));
            await CompleteJobAndFireCallbacksAsync(jobStore, job, outputDescriptor);
        }

        private static StagedObjectRasterOutputDescriptor BuildNormalizedOutputDescriptor(
            string jobId,
            IGeoprocessingOutputObjectStore outputStore,
            (StagedArtifactRasterSourceDescriptor Source, RasterContentIdentity Written, string OutputKey) artifact) => new()
            {
                JobId = jobId,
                AttemptNumber = 1,
                OutputName = StagedRasterImportConstants.OutputName,
                Content = artifact.Written,
                Grid = new RasterOutputGridSummary
                {
                    Width = artifact.Source.DeclaredDimensions!.Width,
                    Height = artifact.Source.DeclaredDimensions.Height,
                    BandCount = artifact.Source.DeclaredDimensions.BandCount,
                    BitsPerSample = artifact.Source.DeclaredDimensions.BitsPerSample,
                },
                ProducingEngine = RasterOutputContract.GdalWorkerEngine,
                Provider = outputStore.Provider,
                StoreReference = outputStore.StoreReference,
                ObjectKey = artifact.OutputKey,
            };

        private async Task CompleteJobAndFireCallbacksAsync(
            IExecutionJobStore jobStore,
            ExecutionJobRecord job,
            StagedObjectRasterOutputDescriptor outputDescriptor)
        {
            var now = DateTimeOffset.UtcNow;
            var succeeded = job with
            {
                Status = ExecutionJobStatus.Succeeded,
                AttemptCount = 1,
                CurrentPhase = "Completed",
                PercentComplete = 100,
                CompletedAt = now,
                UpdatedAt = now,
                ArtifactReferences = [RasterOutputJson.Serialize(outputDescriptor)],
            };
            (await jobStore.TrySetAsync(succeeded)).Should().BeTrue();
            foreach (var callback in _fixture.Services.GetServices<IJobTerminalCallback>())
            {
                await callback.OnTerminalAsync(succeeded, CancellationToken.None);
            }
        }

        public async Task SimulateWorkerFailureAsync(string jobId, string message)
        {
            var jobStore = _fixture.Services.GetRequiredService<IExecutionJobStore>();
            var job = (await jobStore.GetAsync(jobId))!;
            var now = DateTimeOffset.UtcNow;
            var failed = job with
            {
                Status = ExecutionJobStatus.Failed,
                AttemptCount = 1,
                CurrentPhase = "Failed",
                ErrorMessage = message,
                CompletedAt = now,
                UpdatedAt = now,
            };
            (await jobStore.TrySetAsync(failed)).Should().BeTrue();
            foreach (var callback in _fixture.Services.GetServices<IJobTerminalCallback>())
            {
                await callback.OnTerminalAsync(failed, CancellationToken.None);
            }
        }

        public async Task<int> SweepStagedOutputsAsync()
            => (await _fixture.Services.GetRequiredService<GeoprocessingOutputArtifactSweeper>().SweepOnceAsync(CancellationToken.None)).Deleted;

        public async Task<long> ReplayPostgisRegistrationAsync(string jobId)
        {
            var jobStore = _fixture.Services.GetRequiredService<IExecutionJobStore>();
            var registrar = _fixture.Services.GetRequiredService<GeoprocessingRasterOutputRegistrar>();
            var catalog = _fixture.Services.GetRequiredService<IProcessCatalog>();
            var job = (await jobStore.GetAsync(jobId))!;
            var package = GeoprocessingResultPackageFactory.Create(job, catalog);
            var registered = await registrar.EnsureRegisteredAsync(job, package, CancellationToken.None);
            return long.Parse(
                registered.Artifacts.Single().Metadata[RasterOutputArtifactMetadata.RegisteredCatalogRasterId],
                CultureInfo.InvariantCulture);
        }

        public async Task<(IGeoprocessingOutputObjectStore Store, StagedObjectRasterOutputDescriptor Descriptor)> PutStagedOutputAsync(
            string jobId,
            string filePath)
        {
            var store = _fixture.Services.GetRequiredService<IGeoprocessingOutputObjectStore>();
            var opts = _fixture.Services.GetRequiredService<IOptionsMonitor<GeoprocessingOutputStagingOptions>>().CurrentValue;
            var key = GeoprocessingOutputObjectKeys.Build(opts.KeyPrefix, jobId, 1, StagedRasterImportConstants.OutputName, "test.tif");
            RasterContentIdentity identity;
            await using (var fs = File.OpenRead(filePath))
            {
                identity = await store.WriteAsync(key, fs, "image/tiff");
            }

            return (store, new StagedObjectRasterOutputDescriptor
            {
                JobId = jobId,
                AttemptNumber = 1,
                OutputName = StagedRasterImportConstants.OutputName,
                Content = identity,
                ProducingEngine = RasterOutputContract.GdalWorkerEngine,
                Provider = store.Provider,
                StoreReference = store.StoreReference,
                ObjectKey = key,
            });
        }

        public PostgresStagedRasterLoader CreateFailingPostgisLoader(int failOnBlockInsertNumber)
            => new(
                new FailingBlockInsertConnectionProvider(
                    _fixture.Services.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                    failOnBlockInsertNumber),
                _fixture.Services.GetRequiredService<IDatabaseSchemaGuard>(),
                NullLogger<PostgresStagedRasterLoader>.Instance);

        public async Task<long> RegisterStubCloudCogAsync(int layerId, string filePath)
        {
            var key = $"cog/{Guid.NewGuid():N}.tif";
            _stubCloudReader.Files[key] = filePath;
            await using var scope = _fixture.Services.CreateAsyncScope();
            var cogStore = scope.ServiceProvider.GetRequiredService<ICogStore>();
            var registered = await cogStore.RegisterAsync(new CogRegistrationRequest
            {
                LayerId = layerId,
                Name = "stub-cloud-cog",
                Provider = CloudStorageProvider.AwsS3,
                Bucket = "test-cog-bucket",
                ObjectKey = key,
            });
            return registered.Id;
        }

        public Task<ExecutionJobRecord?> GetExecutionJobAsync(string jobId)
            => _fixture.Services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId);

        public async Task<long> CountActiveUploadLeasesAsync(string referenceId)
        {
            StagedArtifactReference.TryParseSessionId(referenceId, out var sessionId).Should().BeTrue();
            await using var scope = _fixture.Services.CreateAsyncScope();
            var tables = scope.ServiceProvider.GetRequiredService<StagedUploadDatabase>();
            await using var conn = await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>().OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {tables.Leases} WHERE session_id = @sessionId AND expires_at > NOW()";
            AddParam(cmd, "@sessionId", sessionId);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }

        public async Task<RasterRowCounts> CountRasterRowsAsync(int layerId)
        {
            await using var scope = _fixture.Services.CreateAsyncScope();
            await using var conn = await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>().OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM honua.raster_data WHERE layer_id = @layerId),
                    (SELECT COUNT(*) FROM honua.raster_blocks b JOIN honua.raster_data d ON d.id = b.raster_data_id WHERE d.layer_id = @layerId),
                    (SELECT COUNT(*) FROM honua.raster_statistics s JOIN honua.raster_data d ON d.id = s.raster_data_id WHERE d.layer_id = @layerId),
                    (SELECT COUNT(*) FROM honua.raster_footprints f JOIN honua.raster_data d ON d.id = f.raster_data_id WHERE d.layer_id = @layerId)
                """;
            AddParam(cmd, "@layerId", layerId);
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            return new RasterRowCounts
            {
                DataRows = reader.GetInt64(0),
                BlockRows = reader.GetInt64(1),
                StatRows = reader.GetInt64(2),
                FootprintRows = reader.GetInt64(3),
            };
        }
    }
}

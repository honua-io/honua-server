// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Geoprocessing.UnitTests.Source.Features.Geoprocessing.Execution;

public sealed class ImportDatasetJobExecutorRasterAndRefreshTests : IDisposable
{
    private readonly string _stagingRoot;

    public ImportDatasetJobExecutorRasterAndRefreshTests()
    {
        _stagingRoot = Path.Join(Path.GetTempPath(), $"honua-import-ds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_stagingRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_stagingRoot))
        {
            Directory.Delete(_stagingRoot, recursive: true);
        }
    }

    [UnitTest]
    public async Task ExecuteAsync_RasterFileWithRasterLayerId_TilesRasterWithoutCallingVectorImport()
    {
        var stagedPath = Path.Join(_stagingRoot, "elevation.tif");
        await File.WriteAllBytesAsync(stagedPath, [0x49, 0x49, 0x2A, 0x00]);
        var fileImport = Substitute.For<IFileImportService>();
        var publishing = Substitute.For<ILayerPublishingService>();
        var rasterImport = Substitute.For<IRasterImportService>();
        rasterImport.DetectFormat("elevation.tif").Returns(SupportedRasterFormat.GeoTiff);
        rasterImport.ImportAsync(Arg.Any<RasterImportRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(RasterImportResult.CreateSuccess(
                rasterId: 91, layerId: 42, name: "Elevation", format: SupportedRasterFormat.GeoTiff,
                srid: 4326, width: 256, height: 256, bandCount: 1, statisticsBands: 1,
                tilesGenerated: 12, duration: TimeSpan.FromMilliseconds(50)));

        var (executor, provider) = CreateExecutor(fileImport, publishing, rasterImport);
        await using (provider)
        {
            var (context, artifacts) = CreateContext("op-raster-only");
            var job = BuildJob(stagedPath, "elevation.tif", rasterLayerId: "42");

            var result = await executor.ExecuteAsync(job, context, CancellationToken.None);

            result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
            await fileImport.DidNotReceiveWithAnyArgs().ImportFileAsync(default!, null, default);
            await rasterImport.Received(1).ImportAsync(
                Arg.Is<RasterImportRequest>(r => r.LayerId == 42 && r.Format == SupportedRasterFormat.GeoTiff),
                null,
                Arg.Any<CancellationToken>());
            var doc = ParseProvenance(artifacts.Should().ContainSingle().Subject);
            doc.RootElement.GetProperty("layerId").GetInt32().Should().Be(42);
            doc.RootElement.GetProperty("tilesGenerated").GetInt32().Should().Be(12);
            doc.RootElement.GetProperty("format").GetString().Should().Be("GeoTiff");
        }
    }

    [UnitTest]
    public async Task ExecuteAsync_CancelledAfterRowsCommitted_RefreshesPublishedSnapshotWithUncancellableToken()
    {
        var stagedPath = Path.Join(_stagingRoot, "roads.geojson");
        await File.WriteAllTextAsync(stagedPath, """{"type":"FeatureCollection","features":[]}""");
        using var cts = new CancellationTokenSource();
        var fileImport = Substitute.For<IFileImportService>();
        fileImport.ImportFileAsync(Arg.Any<ImportRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await cts.CancelAsync();
                return ImportResult.CreateSuccess(
                    tableName: "roads", format: SupportedFileFormat.GeoJson, featureCount: 5,
                    physicalTableName: "imported_roads", schema: "honua_data");
            });
        var refreshTokenObserved = true;
        var publishing = CreatePublishedRoadsService(token => refreshTokenObserved = token.IsCancellationRequested);

        var (executor, provider) = CreateExecutor(fileImport, publishing, rasterImport: null);
        await using (provider)
        {
            var (context, _) = CreateContext("op-cancel-after-commit");
            var job = BuildJob(stagedPath, "roads.geojson", rasterLayerId: null);

            await FluentActions.Awaiting(() => executor.ExecuteAsync(job, context, cts.Token))
                .Should().ThrowAsync<OperationCanceledException>();

            await publishing.Received(1).RefreshMaterializedFeaturesForSourceTableAsync(
                Arg.Any<string>(), "honua_data", "imported_roads", CancellationToken.None);
            refreshTokenObserved.Should().BeFalse("post-commit snapshot refresh must not inherit a cancelled token");
        }
    }

    private static ILayerPublishingService CreatePublishedRoadsService(Action<CancellationToken> onRefresh)
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.FindPublishedSourceLayerAsync(Arg.Any<string>(), Arg.Any<LayerPublishRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<int?>(7));
        publishing.ListPublishedLayersAsync(Arg.Any<string>(), "default", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<PublishedLayerSummary>>([
                new PublishedLayerSummary
                {
                    StorageLayerId = 7,
                    ServiceLayerIndex = 0,
                    LayerName = "Roads",
                    ServiceName = "default",
                    Table = "imported_roads",
                    Schema = "honua_data",
                    GeometryType = "POINT",
                    Srid = 4326,
                    Enabled = true
                }
            ]));
        publishing.RefreshMaterializedFeaturesForSourceTableAsync(
                Arg.Any<string>(), "honua_data", "imported_roads", Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                onRefresh(call.ArgAt<CancellationToken>(3));
                return Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>([]);
            });
        return publishing;
    }

    private (ImportDatasetJobExecutor Executor, ServiceProvider Provider) CreateExecutor(
        IFileImportService fileImport,
        ILayerPublishingService publishing,
        IRasterImportService? rasterImport)
    {
        var services = new ServiceCollection();
        var resolver = Substitute.For<ISecureConnectionResolver>();
        resolver.ResolveConnectionStringAsync("local", Arg.Any<CancellationToken>())
            .Returns("Host=localhost;Database=honua");
        var dbProvider = Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.IDatabaseConnectionProvider>();
        dbProvider.GetConnectionString().Returns("Host=localhost;Database=honua");
        IMetadataV2GraphProvider metadataProvider = new TestMetadataV2GraphProvider(new MetadataV2Graph());

        services.AddSingleton(resolver);
        services.AddSingleton(dbProvider);
        services.AddSingleton(metadataProvider);
        services.AddSingleton(fileImport);
        services.AddSingleton(publishing);
        if (rasterImport is not null)
        {
            services.AddSingleton(rasterImport);
        }

        var provider = services.BuildServiceProvider();
        var options = Substitute.For<IOptionsMonitor<GeoprocessingExecutorOptions>>();
        options.CurrentValue.Returns(new GeoprocessingExecutorOptions { ImportStagingDirectory = _stagingRoot });
        var executor = new ImportDatasetJobExecutor(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ImportDatasetJobExecutor>.Instance,
            options);
        return (executor, provider);
    }

    private static (IJobExecutionContext Context, List<string> Artifacts) CreateContext(string operationId)
    {
        var artifacts = new List<string>();
        var context = Substitute.For<IJobExecutionContext>();
        context.OperationId.Returns(operationId);
        context.When(c => c.PublishArtifactAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => artifacts.Add(call.ArgAt<string>(0)));
        return (context, artifacts);
    }

    private static ExecutionJobRecord BuildJob(string sourcePath, string fileName, string? rasterLayerId)
    {
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = ImportDatasetJobExecutor.HandledProcessId,
            ["protocolProcessId"] = ImportDatasetJobExecutor.HandledProcessId,
            [prefix + "connection"] = "local",
            [prefix + "sourcePath"] = sourcePath,
            [prefix + "fileName"] = fileName,
            [prefix + "tableName"] = "dataset_target",
            [prefix + "layerName"] = "Elevation",
            [prefix + "serviceName"] = "default",
        };
        if (rasterLayerId is not null)
        {
            parameters[prefix + "rasterLayerId"] = rasterLayerId;
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "admin")], "Test"));
        return new ExecutionJobRecord
        {
            OperationId = "op-test",
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new OperationAuditInfo
            {
                SubmitterSecurityContext = JobSecurityContextCapture.Capture(principal, new RbacOptions()),
            },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoprocessing:test",
                Parameters = parameters,
            }
        };
    }

    private static JsonDocument ParseProvenance(string uri)
    {
        const string prefix = "data:application/json;base64,";
        uri.Should().StartWith(prefix);
        return JsonDocument.Parse(Convert.FromBase64String(uri[prefix.Length..]));
    }
}

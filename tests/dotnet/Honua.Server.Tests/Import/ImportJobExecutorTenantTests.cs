// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Import.FileImport.Durable;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class ImportJobExecutorTenantTests
{
    [UnitTest]
    public async Task ExecuteAsync_ImportsAsTheTenantThatSubmittedTheJob()
    {
        var cached = ImportProgress.CreateInitial("job-1", "roads", SupportedFileFormat.GeoJson) with { TenantId = "owner" };
        var result = await RunImportAsync(FileImportJob("job-1"), cached);

        result.TenantContext!.TenantId.Should().Be("owner");
        result.TenantContext.Source.Should().NotBe(
            TenantContextSource.Claim, "a claim would stop the job from resolving the server's own named connection");
    }

    [UnitTest]
    public async Task ExecuteAsync_WithoutCachedProgress_RestoresTenantFromParametersOntoContextAndRequest()
    {
        var job = FileImportJob("job-2", parameterTenantId: "tenant-alpha");
        var result = await RunImportAsync(job, cachedProgress: null);

        result.CapturedRequest!.TenantId.Should().Be("tenant-alpha");
        result.AmbientTenant.Should().Be("tenant-alpha");
        result.TenantContext!.TenantId.Should().Be("tenant-alpha");
        result.WrittenProgress.Should().NotBeEmpty();
        result.WrittenProgress.Should().OnlyContain(item => item.TenantId == "tenant-alpha");
    }

    [UnitTest]
    public async Task ExecuteAsync_WithoutCachedProgressOrParameterTenant_FallsBackToJobAuditTenant()
    {
        var job = FileImportJob("job-3") with
        {
            Audit = new OperationAuditInfo { TenantId = "tenant-audit" },
        };
        var result = await RunImportAsync(job, cachedProgress: null);

        result.CapturedRequest!.TenantId.Should().Be("tenant-audit");
        result.AmbientTenant.Should().Be("tenant-audit");
        result.TenantContext!.TenantId.Should().Be("tenant-audit");
    }

    private sealed record CapturedImportRun
    {
        public ITenantContext? TenantContext { get; init; }
        public ImportRequest? CapturedRequest { get; init; }
        public string? AmbientTenant { get; init; }
        public required IReadOnlyList<ImportProgress> WrittenProgress { get; init; }
    }

    private static async Task<CapturedImportRun> RunImportAsync(ExecutionJobRecord job, ImportProgress? cachedProgress)
    {
        ImportRequest? capturedRequest = null;
        string? ambientTenant = null;
        var importer = Substitute.For<IFileImportService>();
        importer.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<IProgress<ImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedRequest = call.Arg<ImportRequest>();
                ambientTenant = BackgroundJobTenant.Current;
                return ImportResult.CreateFailure("roads", SupportedFileFormat.GeoJson, "stop here");
            });
        ITenantContext? tenantDuringImport = null;
        await using var services = new ServiceCollection()
            .AddScoped<RequestTenantContext>()
            .AddScoped<ITenantContext>(scope => scope.GetRequiredService<RequestTenantContext>())
            .AddScoped(scope =>
            {
                tenantDuringImport = scope.GetRequiredService<ITenantContext>();
                return importer;
            })
            .BuildServiceProvider();
        var (progress, written) = CreateProgressStore(job.OperationId, cachedProgress);

        await new FileImportJobExecutor(
                services.GetRequiredService<IServiceScopeFactory>(), progress, NullLogger<FileImportJobExecutor>.Instance)
            .ExecuteAsync(job, Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        return new CapturedImportRun
        {
            TenantContext = tenantDuringImport,
            CapturedRequest = capturedRequest,
            AmbientTenant = ambientTenant,
            WrittenProgress = written,
        };
    }

    private static (IUniversalProgressStore Store, List<ImportProgress> Written) CreateProgressStore(
        string jobId, ImportProgress? cachedProgress)
    {
        var written = new List<ImportProgress>();
        var progress = Substitute.For<IUniversalProgressStore>();
        progress.GetProgressAsync<ImportProgress>(jobId, Arg.Any<CancellationToken>()).Returns(cachedProgress);
        progress.SetProgressAsync(jobId, Arg.Do<ImportProgress>(written.Add), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return (progress, written);
    }

    private static ExecutionJobRecord FileImportJob(string jobId, string? parameterTenantId = null) => new()
    {
        OperationId = jobId,
        Status = ExecutionJobStatus.Running,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        Spec = new ExecutionJobSpec
        {
            TargetKind = BatchComputeTargetKind.AwsBatch,
            Backend = "in-process",
            Kind = ExecutionJobKind.FileImport,
            WorkloadName = "file-import",
            Parameters = FileImportJobParameters.Build(
                new ImportRequest
                {
                    CloudFileId = "upload-1",
                    FileName = "roads.geojson",
                    TableName = "roads",
                    TenantId = parameterTenantId,
                },
                1)
        }
    };
}

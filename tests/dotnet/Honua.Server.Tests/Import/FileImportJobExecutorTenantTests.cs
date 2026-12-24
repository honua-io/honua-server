// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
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
public sealed class FileImportJobExecutorTenantTests
{
    [UnitTest]
    public async Task ExecuteAsync_ImportsAsTheTenantThatSubmittedTheJob()
    {
        var importer = Substitute.For<IFileImportService>();
        importer.ImportFileAsync(Arg.Any<ImportRequest>(), Arg.Any<IProgress<ImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(ImportResult.CreateFailure("roads", SupportedFileFormat.GeoJson, "stop here"));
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
        var progress = Substitute.For<IUniversalProgressStore>();
        progress.GetProgressAsync<ImportProgress>("job-1", Arg.Any<CancellationToken>())
            .Returns(ImportProgress.CreateInitial("job-1", "roads", SupportedFileFormat.GeoJson) with { TenantId = "owner" });

        await new FileImportJobExecutor(
                services.GetRequiredService<IServiceScopeFactory>(), progress, NullLogger<FileImportJobExecutor>.Instance)
            .ExecuteAsync(FileImportJob(), Substitute.For<IJobExecutionContext>(), CancellationToken.None);

        tenantDuringImport!.TenantId.Should().Be("owner");
        tenantDuringImport.Source.Should().NotBe(
            TenantContextSource.Claim, "a claim would stop the job from resolving the server's own named connection");
    }

    private static ExecutionJobRecord FileImportJob() => new()
    {
        OperationId = "job-1",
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
                new ImportRequest { CloudFileId = "upload-1", FileName = "roads.geojson", TableName = "roads" }, 1)
        }
    };
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportJobExecutorTests
{
    public enum Interruption
    {
        OperatorCancellation,
        LicenseExpiry,
        WorkerShutdown
    }

    [UnitTheory]
    [InlineData(Interruption.OperatorCancellation, MigrationRunStatus.Cancelled)]
    [InlineData(Interruption.LicenseExpiry, MigrationRunStatus.Failed)]
    [InlineData(Interruption.WorkerShutdown, null)]
    public async Task GeoServerJobExecutor_InterruptedImport_EndsItsMigrationRunUnlessItWillResume(
        Interruption interruption, MigrationRunStatus? expected)
    {
        var importer = new ThrowingGeoServerImportService(ThrowingBehavior.ThrowAfterCancellation);
        var runs = Substitute.For<IMigrationRunCatalog>();
        using var provider = new ServiceCollection()
            .AddSingleton<IGeoServerImportService>(importer).AddSingleton(runs).BuildServiceProvider();
        using var license = new CancellationTokenSource();
        using var worker = new CancellationTokenSource();
        var policy = Substitute.For<ILicenseOperationPolicy>();
        policy.OperationCancellation.Returns(license.Token);
        var (jobs, manager, executor) = CreateGeoServerExecutor(provider, policy);
        var request = GeoServerRequest("geoserver-interrupted");
        var progress = GeoServerImportProgress.CreateInitial(request.JobId!, request.GeoServerRestUrl, request.TargetHonuaUrl);
        await manager.SubmitAsync(request, progress, CancellationToken.None);

        var execution = executor.ExecuteAsync(
            (await jobs.GetAsync(request.JobId!))!, Substitute.For<IJobExecutionContext>(), worker.Token);
        await importer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (interruption == Interruption.OperatorCancellation)
        {
            await RecordCancellationAsync(manager, progress);
        }

        (interruption == Interruption.LicenseExpiry ? license : worker).Cancel();
        await ImportExecutionTestJobs.ObserveAsync(execution);

        await runs.Received(expected is null ? 0 : 1).RecordCompletedAsync(
            GeoServerImportProgress.MigrationRunIdFor(request.JobId!), expected ?? Arg.Any<MigrationRunStatus>(), Arg.Any<DateTimeOffset>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }
}

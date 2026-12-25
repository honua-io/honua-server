// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportJobExecutorTests
{
    [UnitTheory]
    [InlineData(ExecutionJobStatus.Cancelled, MigrationRunStatus.Cancelled)]
    [InlineData(ExecutionJobStatus.Failed, MigrationRunStatus.Failed)]
    [InlineData(ExecutionJobStatus.Succeeded, null)]
    public async Task ImportRunTerminalCallback_ImportJobEnded_EndsItsMigrationRunUnlessItSucceeded(
        ExecutionJobStatus ended, MigrationRunStatus? expected)
    {
        var runs = Substitute.For<IMigrationRunCatalog>();
        using var provider = new ServiceCollection().AddSingleton(runs).BuildServiceProvider();
        var (jobs, manager, _) = CreateGeoServerExecutor(provider);
        var request = GeoServerRequest("geoserver-ended");
        await manager.SubmitAsync(
            request,
            GeoServerImportProgress.CreateInitial(request.JobId!, request.GeoServerRestUrl, request.TargetHonuaUrl),
            CancellationToken.None);
        IJobTerminalCallback callback = new ImportRunTerminalCallback(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ImportRunTerminalCallback>.Instance);

        await callback.OnTerminalAsync((await jobs.GetAsync(request.JobId!))! with { Status = ended }, CancellationToken.None);

        await runs.Received(expected is null ? 0 : 1).RecordCompletedAsync(
            GeoServerImportProgress.MigrationRunIdFor(request.JobId!), expected ?? Arg.Any<MigrationRunStatus>(), Arg.Any<DateTimeOffset>(),
            Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }
}

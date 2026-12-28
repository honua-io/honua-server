// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Hosting;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Tests.Features.Infrastructure.Hosting;

public sealed class PeriodicMaintenanceServiceTests
{
    [UnitTest]
    public async Task ExecuteAsync_WhenTickThrowsNonShutdownCancellation_ReportsFailureAndContinuesRunning()
    {
        var completedThirdTick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var invocation = 0;

        var maintenance = new DelegateMaintenance(_ =>
        {
            var current = Interlocked.Increment(ref invocation);
            if (current == 1)
            {
                throw new TaskCanceledException("Simulated HTTP client timeout", new TimeoutException());
            }

            if (current == 2)
            {
                using var unrelatedCts = new CancellationTokenSource();
                unrelatedCts.Cancel();
                throw new OperationCanceledException("Per-operation timeout", unrelatedCts.Token);
            }

            completedThirdTick.TrySetResult();
            return Task.CompletedTask;
        });

        var services = new ServiceCollection();
        services.AddScoped<IPeriodicMaintenance>(_ => maintenance);
        await using var provider = services.BuildServiceProvider();
        using var service = new TestMaintenanceService(provider.GetRequiredService<IServiceScopeFactory>());

        await service.StartAsync(CancellationToken.None);
        await completedThirdTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask!.IsFaulted.Should().BeFalse();
        service.ReportedFailures.Should().HaveCount(2);
        service.ReportedFailures.Should().ContainItemsAssignableTo<OperationCanceledException>();
        Volatile.Read(ref invocation).Should().BeGreaterThanOrEqualTo(3);
    }

    [UnitTest]
    public async Task ExecuteAsync_WhenStoppingTokenCancelledDuringTick_ExitsCleanlyWithoutReportingFailure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var maintenance = new DelegateMaintenance(async ct =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });

        var services = new ServiceCollection();
        services.AddScoped<IPeriodicMaintenance>(_ => maintenance);
        await using var provider = services.BuildServiceProvider();
        using var service = new TestMaintenanceService(provider.GetRequiredService<IServiceScopeFactory>());

        await service.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        service.ReportedFailures.Should().BeEmpty();
    }

    private sealed class DelegateMaintenance(Func<CancellationToken, Task> onRun) : IPeriodicMaintenance
    {
        public Task RunOnceAsync(CancellationToken cancellationToken = default) => onRun(cancellationToken);
    }

    private sealed class TestMaintenanceService(IServiceScopeFactory scopeFactory)
        : PeriodicMaintenanceService<IPeriodicMaintenance>(scopeFactory)
    {
        public ConcurrentQueue<Exception> ReportedFailures { get; } = new();

        protected override TimeSpan Interval => TimeSpan.FromMilliseconds(10);

        protected override void ReportFailure(Exception exception) => ReportedFailures.Enqueue(exception);
    }
}

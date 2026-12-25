// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.Infrastructure.AuditLog;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.HealthCheck;

[Protocol(TestProtocols.TestQuality)]
public sealed class AuditChainHeadPublicationTests
{
    private static readonly AuditChainVerificationOptions Schedule = new() { InitialDelay = TimeSpan.Zero, Interval = TimeSpan.FromDays(1) };

    [UnitTest]
    public async Task HealthCheck_HeadThatWasNeverPublished_IsDegradedOnlyAfterTheAllowance()
    {
        using var server = await StartAsync(new AnchorStore { Fails = true }, new Verifier { AnchorStatus = AuditChainAnchorStatus.NotPublished });

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
        server.Clock.Advance(AuditChainHeadPublication.FirstHeadAllowance);
        var overdue = await server.CheckAsync();

        overdue.Status.Should().Be(HealthStatus.Degraded);
        overdue.Description.Should().Contain("No published chain head").And.NotContain("tampered");
    }

    [UnitTest]
    public async Task HealthCheck_HeadPublishedByALaterPass_IsHealthyAgain()
    {
        var store = new AnchorStore { Fails = true };
        using var server = await StartAsync(store, new Verifier { AnchorStatus = AuditChainAnchorStatus.NotPublished });
        server.Clock.Advance(TimeSpan.FromHours(6));

        store.Fails = false;
        await server.Service.VerifyOnceAsync(CancellationToken.None);

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTheory]
    [InlineData(AuditChainAnchorStatus.Checked, AuditChainAnchorStatus.Checked)]
    [InlineData(AuditChainAnchorStatus.Checked, AuditChainAnchorStatus.Unavailable)]
    public async Task HealthCheck_PublishedHeadThatStopsUpdating_IsDegradedFromTheSecondFailure(
        AuditChainAnchorStatus first, AuditChainAnchorStatus second)
    {
        var verifier = new Verifier { AnchorStatus = first };
        using var server = await StartAsync(new AnchorStore { Fails = true }, verifier);
        server.Clock.Advance(TimeSpan.FromHours(6));
        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);

        verifier.AnchorStatus = second;
        await server.Service.VerifyOnceAsync(CancellationToken.None);
        var failing = await server.CheckAsync();

        failing.Status.Should().Be(HealthStatus.Degraded);
        failing.Description.Should().Contain("Repeated attempts").And.NotContain("tampered");
    }

    [UnitTest]
    public async Task HealthCheck_EmptyAuditLog_HasNoHeadToPublish()
    {
        using var server = await StartAsync(new AnchorStore(), new Verifier { AnchorStatus = AuditChainAnchorStatus.NotPublished, Head = null });
        server.Clock.Advance(TimeSpan.FromHours(6));

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public async Task HealthCheck_ServerWithoutAnAnchorStore_ExpectsNoHead()
    {
        using var server = await StartAsync(store: null, new Verifier { AnchorStatus = AuditChainAnchorStatus.NotConfigured });
        server.Clock.Advance(TimeSpan.FromHours(6));

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public async Task HealthCheck_ServerThatVerifiesNoChain_ExpectsNoHead()
    {
        using var server = await StartAsync(new AnchorStore(), verifier: null);
        server.Clock.Advance(TimeSpan.FromHours(6));

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public Task Verification_DatabaseOutageDuringTheFirstPass_IsRetriedSoonAndLeavesNothingDegraded()
        => AssertRecoversSoonAsync(new AnchorStore(), new Verifier { AnchorStatus = AuditChainAnchorStatus.NotPublished, FailsOnce = true });

    [UnitTest]
    public Task Verification_StorageOutageDuringTheFirstPass_IsRetriedSoonAndLeavesNothingDegraded()
        => AssertRecoversSoonAsync(new AnchorStore { FailsOnce = true }, new Verifier { AnchorStatus = AuditChainAnchorStatus.NotPublished });

    private static async Task AssertRecoversSoonAsync(AnchorStore store, Verifier verifier)
    {
        using var server = new AuditedServer(store, verifier);

        var waits = await server.MeasureWaitsAsync(count: 2);

        waits.Should().Equal(TimeSpan.FromMinutes(1), Schedule.Interval);
        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public async Task Verification_OutageThatLasts_IsRetriedLessAndLessOftenUntilTheNormalInterval()
    {
        using var server = new AuditedServer(
            new AnchorStore { Fails = true }, new Verifier { AnchorStatus = AuditChainAnchorStatus.NotPublished });

        var waits = await server.MeasureWaitsAsync(count: 13);

        waits.Take(3).Should().Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4));
        waits.Should().BeInAscendingOrder();
        waits[^1].Should().Be(Schedule.Interval);
    }

    private static async Task<AuditedServer> StartAsync(AnchorStore? store, Verifier? verifier)
    {
        var server = new AuditedServer(store, verifier);
        await server.RunFirstPassAsync();
        return server;
    }

    private sealed class AuditedServer : IDisposable
    {
        private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
        private readonly AuditChainIntegrityHealthCheck _check;
        private readonly ServiceProvider _services;
        private readonly Verifier? _verifier;

        public AuditedServer(AnchorStore? store, Verifier? verifier)
        {
            _verifier = verifier;
            var publication = new AuditChainHeadPublication(Options.Create(Schedule), Clock);
            var key = new AuditChainKeySnapshot(Convert.ToBase64String(Enumerable.Repeat((byte)0x21, 32).ToArray()));
            var services = new ServiceCollection()
                .AddSingleton(new AuditChainAnchorPublisher(new(store, key), publication, NullLogger<AuditChainAnchorPublisher>.Instance));
            if (verifier is not null)
            {
                services.AddSingleton<IAuditLogIntegrityVerifier>(verifier);
            }

            _services = services.BuildServiceProvider();
            Service = new AuditChainVerificationBackgroundService(
                _services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(Schedule),
                NullLogger<AuditChainVerificationBackgroundService>.Instance)
            {
                Clock = Clock,
            };
            _check = new AuditChainIntegrityHealthCheck(Service, publication);
        }

        public TransitionClock Clock { get; } = new();

        public AuditChainVerificationBackgroundService Service { get; }

        public async Task RunFirstPassAsync()
        {
            await Service.StartAsync(CancellationToken.None);
            await (_verifier?.FirstPass ?? Service.ExecuteTask!).WaitAsync(TimeSpan.FromSeconds(30));
            await Service.StopAsync(CancellationToken.None);
        }

        // Off the test's synchronization context, every pass has ended and the next wait has begun when Advance returns.
        public Task<TimeSpan[]> MeasureWaitsAsync(int count) => Task.Run(async () =>
        {
            _services.GetRequiredService<AuditChainAnchorPublisher>().ExpectHead();
            using var stop = new CancellationTokenSource();
            var schedule = Service.VerifyOnScheduleAsync(stop.Token);
            var waits = Enumerable.Range(0, count).Select(_ => MeasureWait(_verifier!)).ToArray();
            await stop.CancelAsync();
            await schedule.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return waits;
        });

        private TimeSpan MeasureWait(Verifier verifier)
        {
            var passes = verifier.Passes;
            var waited = TimeSpan.Zero;
            while (verifier.Passes == passes && waited <= Schedule.Interval)
            {
                Clock.Advance(Minute);
                waited += Minute;
            }

            return waited;
        }

        public Task<HealthCheckResult> CheckAsync() => _check.CheckHealthAsync(new HealthCheckContext());

        public void Dispose()
        {
            Service.Dispose();
            _services.Dispose();
        }
    }

    private sealed class Verifier : IAuditLogIntegrityVerifier
    {
        private readonly TaskCompletionSource _firstPass = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public AuditChainAnchorStatus AnchorStatus { get; set; }

        public AuditChainHead? Head { get; init; } = new(12, 40, new string('c', 64));

        public bool FailsOnce { get; set; }

        public int Passes { get; private set; }

        public Task FirstPass => _firstPass.Task;

        public Task<AuditIntegrityReport> VerifyAsync(CancellationToken cancellationToken = default)
        {
            Passes++;
            _firstPass.TrySetResult();
            if (FailsOnce)
            {
                FailsOnce = false;
                return Task.FromException<AuditIntegrityReport>(new TimeoutException("Database unavailable"));
            }

            return Task.FromResult(new AuditIntegrityReport
            {
                Verified = true,
                RowsChecked = 12,
                UnhashedRows = 0,
                Head = Head,
                AnchorStatus = AnchorStatus,
            });
        }
    }

    private sealed class AnchorStore : IAuditChainAnchorStore
    {
        public bool Fails { get; set; }

        public bool FailsOnce { get; set; }

        public Task<AuditChainAnchor?> ReadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<AuditChainAnchor?>(null);

        public Task<bool> WriteAsync(AuditChainAnchor anchor, CancellationToken cancellationToken = default)
        {
            var fails = Fails || FailsOnce;
            FailsOnce = false;
            return fails ? Task.FromException<bool>(new UnauthorizedAccessException("Access denied")) : Task.FromResult(true);
        }
    }
}

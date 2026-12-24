// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.Infrastructure.AuditLog;
using Honua.Server.Tests.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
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
        using var server = await AuditedServer.StartAsync(new AnchorStore { Fails = true }, AuditChainAnchorStatus.NotPublished);

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
        server.Clock.Now += AuditChainHeadPublication.FirstHeadAllowance;
        var overdue = await server.CheckAsync();

        overdue.Status.Should().Be(HealthStatus.Degraded);
        overdue.Description.Should().Contain("No published chain head").And.NotContain("tampered");
    }

    [UnitTest]
    public async Task HealthCheck_HeadPublishedByALaterPass_IsHealthyAgain()
    {
        var store = new AnchorStore { Fails = true };
        using var server = await AuditedServer.StartAsync(store, AuditChainAnchorStatus.NotPublished);
        server.Clock.Now += TimeSpan.FromHours(6);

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
        using var server = await AuditedServer.StartAsync(new AnchorStore { Fails = true }, first);
        server.Clock.Now += TimeSpan.FromHours(6);
        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);

        server.Verifier.AnchorStatus = second;
        await server.Service.VerifyOnceAsync(CancellationToken.None);
        var failing = await server.CheckAsync();

        failing.Status.Should().Be(HealthStatus.Degraded);
        failing.Description.Should().Contain("Repeated attempts").And.NotContain("tampered");
    }

    [UnitTest]
    public async Task HealthCheck_EmptyAuditLog_HasNoHeadToPublish()
    {
        using var server = await AuditedServer.StartAsync(new AnchorStore(), AuditChainAnchorStatus.NotPublished, head: null);
        server.Clock.Now += TimeSpan.FromHours(6);

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    [UnitTest]
    public async Task HealthCheck_ServerWithoutAnAnchorStore_ExpectsNoHead()
    {
        using var server = await AuditedServer.StartAsync(store: null, AuditChainAnchorStatus.NotConfigured);
        server.Clock.Now += TimeSpan.FromHours(6);

        (await server.CheckAsync()).Status.Should().Be(HealthStatus.Healthy);
    }

    private sealed class AuditedServer : IDisposable
    {
        private static readonly AuditChainHead Head = new(12, 40, new string('c', 64));
        private readonly AuditChainIntegrityHealthCheck _check;
        private readonly ServiceProvider _services;

        private AuditedServer(IAuditChainAnchorStore? store, Verifier verifier)
        {
            Verifier = verifier;
            var publication = new AuditChainHeadPublication(Options.Create(Schedule), Clock);
            var key = new AuditChainKeySnapshot(Convert.ToBase64String(Enumerable.Repeat((byte)0x21, 32).ToArray()));
            _services = new ServiceCollection()
                .AddSingleton<IAuditLogIntegrityVerifier>(verifier)
                .AddSingleton(new AuditChainAnchorPublisher(new(store, key), publication, NullLogger<AuditChainAnchorPublisher>.Instance))
                .BuildServiceProvider();
            Service = new AuditChainVerificationBackgroundService(
                _services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(Schedule),
                NullLogger<AuditChainVerificationBackgroundService>.Instance);
            _check = new AuditChainIntegrityHealthCheck(Service, publication);
        }

        public SettableClock Clock { get; } = new(DateTimeOffset.UnixEpoch);

        public Verifier Verifier { get; }

        public AuditChainVerificationBackgroundService Service { get; }

        public static Task<AuditedServer> StartAsync(IAuditChainAnchorStore? store, AuditChainAnchorStatus anchorStatus)
            => StartAsync(store, anchorStatus, Head);

        public static async Task<AuditedServer> StartAsync(IAuditChainAnchorStore? store, AuditChainAnchorStatus anchorStatus, AuditChainHead? head)
        {
            var server = new AuditedServer(store, new Verifier { AnchorStatus = anchorStatus, Head = head });
            await server.Service.StartAsync(CancellationToken.None);
            await server.Verifier.FirstPass.WaitAsync(TimeSpan.FromSeconds(30));
            await server.Service.StopAsync(CancellationToken.None);
            return server;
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

        public AuditChainHead? Head { get; init; }

        public Task FirstPass => _firstPass.Task;

        public Task<AuditIntegrityReport> VerifyAsync(CancellationToken cancellationToken = default)
        {
            _firstPass.TrySetResult();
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

        public Task<AuditChainAnchor?> ReadAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<AuditChainAnchor?>(null);

        public Task<bool> WriteAsync(AuditChainAnchor anchor, CancellationToken cancellationToken = default)
            => Fails ? Task.FromException<bool>(new UnauthorizedAccessException("Access denied")) : Task.FromResult(true);
    }
}

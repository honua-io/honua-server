// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AlertChannelCircuitBreakerTests
{
    private const AlertChannelType Webhook = AlertChannelType.Webhook;

    private readonly AdjustableAlertClock _time = new();
    private readonly InMemoryAlertChannelDeliveryStateStore _store = new();

    private AlertChannelCircuitBreaker Create(int threshold = 3, TimeSpan? cooldown = null)
        => new(_store, Options.Create(new AlertOptions
        {
            Dispatch = new AlertDispatchOptions
            {
                CircuitBreakerThreshold = threshold,
                CircuitBreakerCooldown = cooldown ?? TimeSpan.FromMinutes(5),
            },
        }), _time);

    // What the dispatch store's dead-letter does to the channel row in the same transaction.
    private Task<bool> DeadLetterAsync(AlertChannelCircuitBreaker breaker)
        => breaker.DeadLetterTrip(Webhook) is { } trip ? _store.RecordDeadLetterAsync(trip) : Task.FromResult(false);

    [UnitTest]
    public async Task AdmitDelivery_WhenClosed_AdmitsAsClosed()
    {
        var breaker = Create();
        (await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Closed);
    }

    [UnitTest]
    public async Task RecordDeadLetter_TripsOpenAtThreshold_AndDefersDelivery()
    {
        var breaker = Create(threshold: 3, cooldown: TimeSpan.FromMinutes(10));

        (await DeadLetterAsync(breaker)).Should().BeFalse("below threshold");
        (await DeadLetterAsync(breaker)).Should().BeFalse("below threshold");
        (await DeadLetterAsync(breaker)).Should().BeTrue("threshold reached — breaker opens");

        (await breaker.IsOpenAsync(Webhook, CancellationToken.None)).Should().BeTrue();
        (await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Denied);
        (await breaker.NextProbeAtAsync(Webhook, CancellationToken.None)).Should().Be(_time.GetUtcNow().AddMinutes(10));
    }

    [UnitTest]
    public async Task AdmitDelivery_AfterCooldown_AdmitsSingleHalfOpenProbe()
    {
        var breaker = Create(threshold: 1, cooldown: TimeSpan.FromMinutes(5));
        await DeadLetterAsync(breaker);

        _time.Advance(TimeSpan.FromMinutes(5));
        (await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Probe, "cooldown elapsed — one probe admitted");
        (await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Denied, "the probe window was pushed out; no second concurrent probe");
    }

    [UnitTest]
    public async Task RecordSuccess_OfTheProbe_ClosesBreaker()
    {
        var breaker = Create(threshold: 1);
        await DeadLetterAsync(breaker);
        _time.Advance(TimeSpan.FromMinutes(5));
        var probe = await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None);

        await breaker.RecordSuccessAsync(Webhook, probe, CancellationToken.None);

        (await breaker.IsOpenAsync(Webhook, CancellationToken.None)).Should().BeFalse();
        (await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Closed);
    }

    [UnitTest]
    public async Task RecordSuccess_AdmittedBeforeTheTrip_LeavesTheCircuitOpen()
    {
        var breaker = Create(threshold: 1);
        var inFlight = await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None);
        await DeadLetterAsync(breaker);

        await breaker.RecordSuccessAsync(Webhook, inFlight, CancellationToken.None);

        (await breaker.IsOpenAsync(Webhook, CancellationToken.None)).Should().BeTrue("only the probe's success proves the channel recovered");
    }

    [UnitTest]
    public async Task CircuitBreaking_WhenDisabled_NeverTrips()
    {
        var breaker = Create(threshold: 0);

        for (var i = 0; i < 10; i++)
        {
            (await DeadLetterAsync(breaker)).Should().BeFalse();
        }

        (await breaker.IsOpenAsync(Webhook, CancellationToken.None)).Should().BeFalse();
        (await breaker.AdmitDeliveryAsync(Webhook, CancellationToken.None)).Should().Be(AlertCircuitAdmission.Closed);
    }

    [UnitTest]
    public void ComputeNextAttempt_WhenInitialBackoffMultipliedOverflows_ClampsToMaxBackoff()
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var options = new AlertDispatchOptions
        {
            InitialBackoff = TimeSpan.FromTicks(long.MaxValue / 4),
            MaxBackoff = TimeSpan.FromMinutes(5)
        };

        var nextAttempt = AlertDispatchRetryPolicy.ComputeNextAttempt(attemptNumber: 10, now, options);

        nextAttempt.Should().Be(now + options.MaxBackoff);
    }
}

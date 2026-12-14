// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class AlertNotificationRateLimiterTests
{
    private readonly AdjustableAlertClock _time = new();
    private readonly InMemoryAlertChannelDeliveryStateStore _store = new();

    private AlertNotificationRateLimiter Create(int maxPerMinute)
        => new(_store, Options.Create(new AlertOptions
        {
            Dispatch = new AlertDispatchOptions { MaxNotificationsPerMinutePerChannel = maxPerMinute },
        }), _time);

    [UnitTest]
    public async Task TryAcquire_UnderCap_AdmitsUpToLimit()
    {
        var limiter = Create(maxPerMinute: 3);

        for (var i = 0; i < 3; i++)
        {
            (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeTrue();
        }

        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeFalse(
            "the fourth acquisition within the window exceeds the cap of 3");
    }

    [UnitTest]
    public async Task TryAcquire_ZeroCap_AlwaysAdmits()
    {
        var limiter = Create(maxPerMinute: 0);

        for (var i = 0; i < 1000; i++)
        {
            (await limiter.TryAcquireAsync(AlertChannelType.Slack, CancellationToken.None)).Should().BeTrue(
                "a cap of 0 disables rate limiting");
        }
    }

    [UnitTest]
    public async Task TryAcquire_IsPerChannel()
    {
        var limiter = Create(maxPerMinute: 1);

        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeTrue();
        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeFalse();
        (await limiter.TryAcquireAsync(AlertChannelType.Slack, CancellationToken.None)).Should().BeTrue();
    }

    [UnitTest]
    public async Task TryAcquire_NextWindow_FreesCapacityAfterOneMinute()
    {
        var limiter = Create(maxPerMinute: 1);

        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeTrue();
        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeFalse();

        _time.Advance(TimeSpan.FromSeconds(61));
        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeTrue(
            "the earlier admission aged out of the one-minute window");
    }

    [UnitTest]
    public async Task TryAcquire_FromATaskWhoseClockLagsSlightly_CountsAgainstTheSameWindow()
    {
        var limiter = Create(maxPerMinute: 1);
        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeTrue();

        _time.Advance(TimeSpan.FromSeconds(-5));

        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeFalse(
            "a few seconds of skew between tasks must not open a second window");
    }

    [UnitTest]
    public async Task TryAcquire_AfterClockMovesBackwards_StartsANewWindow()
    {
        var limiter = Create(maxPerMinute: 1);
        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeTrue();

        _time.Advance(TimeSpan.FromMinutes(-10));

        (await limiter.TryAcquireAsync(AlertChannelType.Webhook, CancellationToken.None)).Should().BeTrue(
            "a window that starts in the future cannot throttle the channel for the size of the jump");
    }
}

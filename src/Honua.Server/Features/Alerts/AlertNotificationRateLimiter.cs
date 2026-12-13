// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

// A capped dispatch is rescheduled and is not dead-lettered; the cap is shared by every dispatcher task.
internal sealed class AlertNotificationRateLimiter
{
    private readonly IAlertChannelDeliveryStateStore _store;
    private readonly AlertDispatchOptions _dispatch;
    private readonly TimeProvider _time;

    public AlertNotificationRateLimiter(
        IAlertChannelDeliveryStateStore store,
        IOptions<AlertOptions> options,
        TimeProvider time)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _dispatch = options?.Value.Dispatch ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public Task<bool> TryAcquireAsync(AlertChannelType channelType, CancellationToken cancellationToken)
    {
        var maxPerMinute = _dispatch.MaxNotificationsPerMinutePerChannel;
        if (maxPerMinute <= 0)
        {
            return Task.FromResult(true);
        }

        var window = new AlertChannelSendWindow(channelType, maxPerMinute, _time.GetUtcNow());
        return _store.TryCountSendAsync(window, cancellationToken);
    }
}

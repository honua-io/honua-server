// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Domain;

namespace Honua.Core.Features.Alerts.Abstractions;

public enum AlertSinkCheckStatus
{
    Healthy = 0,

    Misconfigured = 1,

    Unauthorized = 2,

    Unreachable = 3,
}

public sealed record AlertSinkSelfCheckResult(
    AlertChannelType ChannelType,
    AlertSinkCheckStatus Status,
    string Summary);

public interface IAlertDeliverySelfCheck
{
    AlertChannelType ChannelType { get; }

    Task<AlertSinkSelfCheckResult> CheckAsync(CancellationToken cancellationToken = default);
}

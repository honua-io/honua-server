// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Alerts.Abstractions;

public sealed record AlertSubscriptionHealth(int Pending, int Confirmed);

// Reads who will actually receive operations alerts; null when the server is not allowed to read it.
public interface IAlertSubscriptionHealthReader
{
    Task<AlertSubscriptionHealth?> ReadAsync(CancellationToken cancellationToken);
}

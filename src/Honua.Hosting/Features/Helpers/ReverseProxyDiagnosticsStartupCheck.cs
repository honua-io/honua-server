// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Hosting;

namespace Honua.Infrastructure.Helpers;

internal sealed class ReverseProxyDiagnosticsStartupCheck(
    ReverseProxyDiagnosticsTracker tracker) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        tracker.EvaluateStartupConfiguration();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

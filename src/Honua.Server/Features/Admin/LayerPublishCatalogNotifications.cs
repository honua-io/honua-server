// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Admin;

// A catalog change is already committed. A listener outage is logged and never fails the request.
internal static class LayerPublishCatalogNotifications
{
    public static async Task BroadcastAsync(IServiceProvider services, ILogger logger)
    {
        var notifications = services.GetService<IMcpNotificationPublisher>();
        if (notifications is null)
        {
            return;
        }

        await NotifyAsync(() => notifications.BroadcastResourcesListChanged(), logger).ConfigureAwait(false);
        await NotifyAsync(() => notifications.BroadcastToolsListChanged(), logger).ConfigureAwait(false);
    }

    private static async Task NotifyAsync(Func<ValueTask<int>> notify, ILogger logger)
    {
        try
        {
            await notify().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LayerPublishingLog.CatalogNotificationFailed(logger, exception);
        }
    }
}

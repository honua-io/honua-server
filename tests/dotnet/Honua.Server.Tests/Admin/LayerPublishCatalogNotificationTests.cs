// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Admin;

public sealed class LayerPublishCatalogNotificationTests
{
    [UnitTest]
    public async Task BroadcastAsync_PublishesBothLists()
    {
        var notifications = new CountingPublisher();
        var services = new ServiceCollection().AddSingleton<IMcpNotificationPublisher>(notifications).BuildServiceProvider();

        await LayerPublishCatalogNotifications.BroadcastAsync(services, NullLogger.Instance);

        Assert.Equal(1, notifications.Resources);
        Assert.Equal(1, notifications.Tools);
    }

    [UnitTest]
    public async Task BroadcastAsync_ContinuesWhenOneListFails()
    {
        var notifications = new CountingPublisher { FailResources = true };
        var services = new ServiceCollection().AddSingleton<IMcpNotificationPublisher>(notifications).BuildServiceProvider();

        await LayerPublishCatalogNotifications.BroadcastAsync(services, NullLogger.Instance);

        Assert.Equal(1, notifications.Tools);
    }

    private sealed class CountingPublisher : IMcpNotificationPublisher
    {
        public int Resources { get; private set; }

        public int Tools { get; private set; }

        public bool FailResources { get; init; }

        public ValueTask<bool> PublishProgress(string sessionId, string progressToken, double progress, double? total, string? message)
            => new(false);

        public ValueTask<int> BroadcastResourcesListChanged()
        {
            if (FailResources)
            {
                throw new IOException("listener down");
            }

            Resources++;
            return new(1);
        }

        public ValueTask<int> BroadcastToolsListChanged()
        {
            Tools++;
            return new(1);
        }
    }
}

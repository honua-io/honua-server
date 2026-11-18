// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Admin;

public sealed class LayerPublishCatalogNotificationTests
{
    [UnitTest]
    public async Task BroadcastAsync_PublishesBothLists()
    {
        var notifications = Substitute.For<IMcpNotificationPublisher>();
        notifications.BroadcastResourcesListChanged().Returns(new ValueTask<int>(1));
        notifications.BroadcastToolsListChanged().Returns(new ValueTask<int>(1));
        var services = new ServiceCollection()
            .AddSingleton(notifications)
            .BuildServiceProvider();

        await LayerPublishCatalogNotifications.BroadcastAsync(services, NullLogger.Instance);

        await notifications.Received(1).BroadcastResourcesListChanged();
        await notifications.Received(1).BroadcastToolsListChanged();
    }

    [UnitTest]
    public async Task BroadcastAsync_ContinuesWhenOneListFails()
    {
        var notifications = Substitute.For<IMcpNotificationPublisher>();
        notifications.BroadcastResourcesListChanged()
            .Returns(ValueTask.FromException<int>(new IOException("listener down")));
        notifications.BroadcastToolsListChanged().Returns(new ValueTask<int>(1));
        var services = new ServiceCollection()
            .AddSingleton(notifications)
            .BuildServiceProvider();

        await LayerPublishCatalogNotifications.BroadcastAsync(services, NullLogger.Instance);

        await notifications.Received(1).BroadcastToolsListChanged();
    }
}

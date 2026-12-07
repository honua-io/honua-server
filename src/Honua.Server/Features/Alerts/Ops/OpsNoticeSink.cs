// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Alerts.Abstractions;

namespace Honua.Alerts.Ops;

internal sealed partial class OpsNoticeSink(IServiceScopeFactory scopeFactory, ILogger<OpsNoticeSink> logger) : IOpsNoticeSink
{
    public async Task RaiseAsync(OpsNotice notice, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notice);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var notifications = scope.ServiceProvider.GetService<OpsNotificationService>();
            if (notifications is not null)
            {
                await notifications.NotifyAsync(ToNotification(notice), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogNoticeFailed(logger, notice.Source, notice.DedupeIdentifier, ex);
        }
    }

    internal static OpsNotification ToNotification(OpsNotice notice)
        => new()
        {
            Source = notice.Source,
            Severity = notice.Severity,
            Title = notice.Title,
            Body = notice.Body,
            WhatToDo = notice.WhatToDo,
            DedupeIdentifier = notice.DedupeIdentifier,
            Attributes = notice.Attributes,
        };

    [LoggerMessage(EventId = 9455, Level = LogLevel.Warning, Message = "Ops notice from {Source} ({DedupeIdentifier}) could not be enqueued.")]
    private static partial void LogNoticeFailed(ILogger logger, string source, string dedupeIdentifier, Exception exception);
}

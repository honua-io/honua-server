// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Net.Sockets;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal static class ReleaseReconciliationTransientErrors
{
    internal static readonly TimeSpan RetryLimit = TimeSpan.FromMinutes(30);

    public static bool MayRetry(Exception exception, WorkflowOperationRecord? operation)
        => IsTransient(exception) &&
            (operation?.TransientFailureSince is not { } since || DateTimeOffset.UtcNow - since < RetryLimit);

    public static async Task RecordDeferralAsync(
        IWorkflowOperationStore workflowStore,
        WorkflowOperationRecord? operation,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || operation is null or { TransientFailureSince: not null })
        {
            return;
        }

        try
        {
            // UpdatedAt stays as it is, because a waiting restore measures its provider timeout from it.
            await workflowStore
                .TrySetAsync(operation with { TransientFailureSince = DateTimeOffset.UtcNow }, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransient(ex))
        {
            // The store is unavailable too, so the retry window starts on a later pass.
        }
    }

    public static bool IsTransient(Exception exception)
        => exception switch
        {
            AggregateException aggregate => aggregate.InnerExceptions.Any(IsTransient),
            // The provider's own verdict separates an outage from a permanent error such as a missing column.
            DbException database => database.IsTransient,
            FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException or PathTooLongException => false,
            // The Compose executor client reports a lost or silent connection as a plain IOException.
            OperationCanceledException or TimeoutException or SocketException or HttpRequestException
                or IOException or DeployProviderTransientException => true,
            _ => exception.InnerException is { } inner && IsTransient(inner)
        };
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Net.Sockets;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal static class ReleaseReconciliationTransientErrors
{
    public static bool IsTransient(Exception exception, bool outerCancellationRequested)
        => exception switch
        {
            TimeoutException => true,
            SocketException => true,
            HttpRequestException => true,
            IOException => true,
            DbException => true,
            DeployProviderTransientException => true,
            OperationCanceledException => !outerCancellationRequested,
            AggregateException aggregate => aggregate.InnerExceptions.Any(inner => IsTransient(inner, outerCancellationRequested)),
            _ => exception.InnerException is { } inner && IsTransient(inner, outerCancellationRequested)
        };
}

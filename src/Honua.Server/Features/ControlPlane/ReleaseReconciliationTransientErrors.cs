// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Net.Sockets;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal static class ReleaseReconciliationTransientErrors
{
    public static bool ShouldDefer(Exception exception, CancellationToken callerCancellation, CancellationTokenSource reconciliationCancellation)
        => callerCancellation.IsCancellationRequested || reconciliationCancellation.IsCancellationRequested
            ? IsTransientInfrastructure(exception)
            : IsTransient(exception);

    public static bool IsTransient(Exception exception)
        => exception switch
        {
            OperationCanceledException => true,
            AggregateException aggregate => aggregate.InnerExceptions.Any(IsTransient),
            _ => IsTransientCore(exception) || (exception.InnerException is { } inner && IsTransient(inner))
        };

    public static bool IsTransientInfrastructure(Exception exception)
        => exception switch
        {
            AggregateException aggregate => aggregate.InnerExceptions.Any(IsTransientInfrastructure),
            _ => IsTransientCore(exception) || (exception.InnerException is { } inner && IsTransientInfrastructure(inner))
        };

    private static bool IsTransientCore(Exception exception)
        => exception is TimeoutException
            or SocketException
            or HttpRequestException
            or IOException
            or DbException
            or DeployProviderTransientException;
}

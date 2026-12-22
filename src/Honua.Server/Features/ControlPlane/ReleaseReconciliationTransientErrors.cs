// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Net.Sockets;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.ControlPlane;

internal static class ReleaseReconciliationTransientErrors
{
    public static bool IsTransient(Exception exception)
        => Matches(exception, includeUncancelledOperationCanceled: true);

    public static bool IsTransientInfrastructure(Exception exception)
        => Matches(exception, includeUncancelledOperationCanceled: false);

    private static bool Matches(Exception exception, bool includeUncancelledOperationCanceled)
        => exception switch
        {
            TimeoutException => true,
            SocketException => true,
            HttpRequestException => true,
            IOException => true,
            DbException => true,
            DeployProviderTransientException => true,
            OperationCanceledException => includeUncancelledOperationCanceled,
            AggregateException aggregate => aggregate.InnerExceptions.Any(inner => Matches(inner, includeUncancelledOperationCanceled)),
            _ => exception.InnerException is { } inner && Matches(inner, includeUncancelledOperationCanceled)
        };
}

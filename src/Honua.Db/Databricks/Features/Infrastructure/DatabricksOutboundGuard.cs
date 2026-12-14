// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.Db.Databricks.Features.Infrastructure;

internal static class DatabricksOutboundGuard
{
    internal const string DisallowedWorkspaceAddressMessage =
        "The Databricks workspace destination is not a public address.";

    private const int MaxConnectionsPerWorkspace = 32;

    private static readonly PinnedDnsFailureMessages PinnedConnectionFailures = new(
        DisallowedWorkspaceAddressMessage,
        "Unable to connect to the Databricks workspace destination.");

    public static PinnedDnsHandlerOptions CreatePinnedDnsOptions(
        bool allowPrivateNetworkEndpoints = false,
        Func<string, CancellationToken, Task<IPAddress[]>>? hostAddressResolver = null)
        => new()
        {
            Messages = PinnedConnectionFailures,
            MaxConnectionsPerServer = MaxConnectionsPerWorkspace,
            HostAddressResolver = hostAddressResolver,
            AllowUnsafeLocalUrls = allowPrivateNetworkEndpoints ? static () => true : null,
        };
}

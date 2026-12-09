// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Security.Abstractions;

namespace Honua.Server.Features.Operations;

// A published layer is recorded against the connection id that deletion and listing look up, so a
// registered connection name is swapped for its id before validation or a proposal seals the request.
internal sealed class ServicePublishConnections(ISecureConnectionResolver resolver, ISecureConnectionRegistry? registry = null)
{
    public async Task<OperationRequest> CanonicalizeAsync(OperationRequest request, CancellationToken cancellationToken)
    {
        if (registry is null || string.IsNullOrWhiteSpace(request.ConnectionId) || Guid.TryParse(request.ConnectionId, out _))
        {
            return request;
        }

        var connection = await registry.GetConnectionByNameAsync(request.ConnectionId, cancellationToken).ConfigureAwait(false);
        return connection is null ? request : request with { ConnectionId = connection.ConnectionId.ToString("D") };
    }

    public Task<string> ResolveConnectionStringAsync(Guid connectionId, CancellationToken cancellationToken)
        => resolver.ResolveConnectionStringAsync(connectionId, cancellationToken);

    public static Guid RequireId(OperationRequest request)
        => Guid.TryParse(request.ConnectionId, out var connectionId)
            ? connectionId
            : throw new ArgumentException(UnknownConnectionMessage(request.ConnectionId));

    public static string UnknownConnectionMessage(string? connectionKey)
        => string.IsNullOrWhiteSpace(connectionKey)
            ? "service.publish requires a 'connectionId' on the operation request."
            : $"Connection '{connectionKey}' is not a registered connection. Pass a connection id from the connections list.";
}

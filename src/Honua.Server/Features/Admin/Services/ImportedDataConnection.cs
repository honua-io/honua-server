// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Features.Admin.Services;

internal sealed class ImportedDataConnection(IServiceProvider services) : IImportedDataConnection
{
    public async Task<Guid?> EnsureConnectionIdAsync(CancellationToken cancellationToken)
    {
        await ManagedImportConnection.EnsureAsync(services, cancellationToken).ConfigureAwait(false);
        if (await ManagedImportConnection.ResolveOwnerAsync(services, cancellationToken).ConfigureAwait(false) is not { } owner)
        {
            return null;
        }

        var connection = await services.GetRequiredService<ISecureConnectionRegistry>()
            .GetConnectionAsync(owner, cancellationToken).ConfigureAwait(false);
        return connection is { IsActive: true } ? connection.ConnectionId : null;
    }

    public Task<string?> ResolveConnectionStringAsync(CancellationToken cancellationToken)
        => ManagedImportConnection.ResolveCurrentConnectionStringAsync(services, cancellationToken);
}

// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Features.Infrastructure.AuditLog;

// Refuses startup outside Development/Test when the audit log already contains keyed rows
// and AuditLog:ChainVerification:Key is unset, preventing silent downgrade to unkeyed digests.
internal sealed class AuditChainKeyStartupCheck(
    AuditChainKeySnapshot keySnapshot,
    IHostEnvironment environment,
    IServiceScopeFactory scopeFactory) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (AuditChainKeyMaterial.IsConfigured(keySnapshot.Key)
            || environment.IsDevelopment()
            || environment.IsEnvironment("Test"))
        {
            return;
        }

        using var scope = scopeFactory.CreateScope();
        var probe = scope.ServiceProvider.GetService<IAuditChainKeyStateProbe>();
        if (probe is null)
        {
            return;
        }

        if (await probe.HasKeyedRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"{AuditChainKeyMaterial.DefaultSettingName} is required because the audit log already contains keyed rows. " +
                "Restore the configured chain key before starting.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

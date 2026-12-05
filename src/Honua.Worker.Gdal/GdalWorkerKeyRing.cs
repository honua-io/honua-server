// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Aws.Security;
using Honua.ControlPlane.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Worker.Gdal;

internal static class GdalWorkerKeyRing
{
    public static void AddGdalWorkerKeyRing(this IServiceCollection services, IConfiguration configuration, bool allowEphemeral)
    {
        var settings = ManagedKeyProviderSettings.Read(configuration, allowEphemeral, keyRingOnly: true);
        var builder = services.AddDataProtection().SetApplicationName(ManagedKeyRingProtection.ApplicationName);
        if (!settings.IsManaged)
        {
            builder.UseEphemeralDataProtectionProvider();
            return;
        }

        builder.DisableAutomaticKeyGeneration();
        ManagedKeyRingProtection.Register(services, _ => settings.CreateKeyRingKey(AwsKmsWrappingKey.Create));
        ManagedKeyRingProtection.RegisterPostgresRepository(services);
        services.AddHostedService<GdalWorkerKeyRingStartup>();
    }
}

// The serving host creates the ring. A worker must read every retained key before it can claim a job.
internal sealed class GdalWorkerKeyRingStartup(
    PostgresDataProtectionKeyRepository repository, ManagedKeyRingProtection protection) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var elements = await repository.ReadAllElementsAsync(allowMissing: false, cancellationToken).ConfigureAwait(false);
        if (!elements.Any(static element => element.Name == "key"))
        {
            throw new InvalidOperationException("The serving host must initialize the shared data protection key ring before the worker starts.");
        }

        await ManagedKeyRingProtection.ValidateAsync(elements, protection, cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

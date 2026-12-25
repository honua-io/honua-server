// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.ObjectStorage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Infrastructure.AuditLog;

internal static class AuditChainVerificationServiceCollectionExtensions
{
    public static IServiceCollection AddAuditChainVerification(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // A present key that is not usable fails startup. Outside Development/Test, startup
        // also refuses to proceed without a key once keyed rows already exist in the audit store.
        services.TryAddSingleton(new AuditChainKeySnapshot(
            configuration[AuditChainVerificationOptions.SectionName + ":Key"],
            configuration[AuditChainVerificationOptions.SectionName + ":PreviousKey"]));

        services
            .AddOptions<AuditChainVerificationOptions>()
            .Bind(configuration.GetSection(AuditChainVerificationOptions.SectionName));

        services.AddHostedService<AuditChainKeyStartupCheck>();
        AddAnchor(services, configuration);

        // Register once; expose as the integrity signal source and the hosted verification loop.
        services.AddSingleton<AuditChainVerificationBackgroundService>();
        services.AddSingleton<IAuditChainIntegritySignal>(
            static sp => sp.GetRequiredService<AuditChainVerificationBackgroundService>());
        // The verification pass opens a connection on its interval. Skip it on the
        // event-handler Lambdas, whose pool is released when the invocation ends.
        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            services.AddHostedService(static sp => sp.GetRequiredService<AuditChainVerificationBackgroundService>());
        }

        return services;
    }

    private static void AddAnchor(IServiceCollection services, IConfiguration configuration)
    {
        var options = new AuditChainVerificationOptions();
        configuration.GetSection(AuditChainVerificationOptions.SectionName).Bind(options);
        services.TryAddSingleton(static sp => new AuditChainHeadPublication(
            sp.GetRequiredService<IOptions<AuditChainVerificationOptions>>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.TryAddSingleton(static sp => new AuditChainAnchorPublisher(
            new(sp.GetService<IAuditChainAnchorStore>(), sp.GetRequiredService<AuditChainKeySnapshot>()),
            sp.GetRequiredService<AuditChainHeadPublication>(),
            sp.GetRequiredService<ILogger<AuditChainAnchorPublisher>>()));

        // Local file storage shares the server's disk and may not outlive the container, so it is not an anchor.
        if (!options.AnchorEnabled || ReadStorageProvider(configuration) == CloudStorageProvider.Local)
        {
            return;
        }

        var folder = options.AnchorFolder;
        ArgumentException.ThrowIfNullOrWhiteSpace(folder, AuditChainVerificationOptions.SectionName + ":AnchorFolder");
        services.TryAddSingleton<IAuditChainAnchorStore>(sp =>
            new StorageAuditChainAnchorStore(sp.GetRequiredService<ICloudFileStorage>(), folder));
        services.AddSingleton<IObjectStorageServerFolders>(new AuditChainAnchorServerFolders(folder));
        services.PostConfigure<CloudStorageOptions>(storage => storage.DeleteProtectedFolders.Add(folder));
    }

    private static CloudStorageProvider ReadStorageProvider(IConfiguration configuration)
        => CloudStorageProviderSetting.Parse(
            configuration[CloudStorageProviderSetting.ConfigurationKey]
            ?? Environment.GetEnvironmentVariable(CloudStorageProviderSetting.EnvironmentVariable));
}

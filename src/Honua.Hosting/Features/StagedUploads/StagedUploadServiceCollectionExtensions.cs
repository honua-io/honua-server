// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.StagedUploads;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.StagedUploads;

internal static class StagedUploadServiceCollectionExtensions
{
    // Uploads need both a session store and a content store, and some databases and storage providers have none.
    public static bool SupportsStagedUploads(this IServiceProviderIsService registrations)
        => registrations.IsService(typeof(IStagedUploadSessionStore)) && registrations.IsService(typeof(IStagedContentStore));

    // Factories keep startup validation from requiring the optional stores.
    public static IServiceCollection AddStagedUploads(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<StagedUploadOptions>()
            .Bind(configuration.GetSection(StagedUploadOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<StagedUploadOptions>, StagedUploadOptionsValidator>();
        services.AddScoped(provider => new StagedUploadService(
            provider.GetRequiredService<IStagedUploadSessionStore>(),
            provider.GetRequiredService<IStagedContentStore>(),
            provider.GetRequiredService<IOptions<StagedUploadOptions>>(),
            provider.GetRequiredService<IOptions<LimitsOptions>>()));
        services.AddScoped(provider => new StagedUploadCompleter(
            provider.GetRequiredService<IStagedUploadSessionStore>(),
            provider.GetRequiredService<IStagedContentStore>(),
            provider.GetRequiredService<IOptions<StagedUploadOptions>>(),
            provider.GetRequiredService<IOptions<FileUploadSecurityOptions>>(),
            provider.GetService<ILeaseStore>()));
        services.AddStagedArtifactLeases();
        services.AddScoped(provider => new StagedUploadMaintenance(
            provider.GetRequiredService<IStagedUploadCleanupStore>(),
            provider.GetRequiredService<IStagedContentStore>(),
            provider.GetRequiredService<IOptions<StagedUploadOptions>>(),
            provider.GetRequiredService<ILogger<StagedUploadMaintenance>>()));
        services.AddScoped(provider => new StagedUploadOrphanSweep(
            provider.GetRequiredService<IStagedUploadCleanupStore>(),
            provider.GetRequiredService<IStagedContentInventory>(),
            provider.GetRequiredService<IStagedContentStore>(),
            provider.GetRequiredService<IOptions<StagedUploadOptions>>(),
            provider.GetRequiredService<ILogger<StagedUploadOrphanSweep>>()));
        if (!ControlPlaneEventHandlerHost.IsEventHandler(configuration))
        {
            services.AddHostedService<StagedUploadMaintenanceService>();
            services.AddHostedService<StagedUploadOrphanSweepService>();
        }

        return services;
    }

    private static void AddStagedArtifactLeases(this IServiceCollection services)
    {
        services.AddScoped<IStagedArtifactLeases>(provider => new StagedArtifactLeases(
            provider.GetRequiredService<IStagedArtifactLeaseStore>(),
            provider.GetRequiredService<IStagedContentStore>(),
            provider.GetRequiredService<IOptions<StagedUploadOptions>>()));
        services.AddSingleton<StagedArtifactHolds>();
    }
}

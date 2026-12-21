// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Honua.FileStorage;

public static class FileStorageServiceCollectionExtensions
{
    public static IServiceCollection AddCloudFileStorage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        RegisterUploadProgressStore(services);

        // Bind configuration
        var section = configuration.GetSection("FileStorage");
        services.Configure<CloudStorageOptions>(section);
        services.PostConfigure<CloudStorageOptions>(options =>
        {
            ResolveCloudStorageSecrets(options);
            EnsureLocalStorageDefaults(options, section);
        });

        // Bind provider-specific options
        var localSection = section.GetSection("LocalStorage");
        if (localSection.Exists())
        {
            services.Configure<LocalStorageOptions>(localSection);
        }
        else
        {
            // Default local storage path if not configured
            var defaultLocalOptions = new LocalStorageOptions
            {
                // Path.Combine is safe here: Path.GetTempPath() is the OS temp directory and
                // "honua-storage" is a fixed relative literal, neither externally controlled.
                BasePath = section.GetValue("LocalStorage:BasePath", null as string)
                           ?? Path.Join(Path.GetTempPath(), "honua-storage"),
                CreateDirectoryIfNotExists = section.GetValue("LocalStorage:CreateDirectoryIfNotExists", true)
            };
            services.AddSingleton<Microsoft.Extensions.Options.IOptions<LocalStorageOptions>>(
                Microsoft.Extensions.Options.Options.Create(defaultLocalOptions));
        }

        var provider = CloudStorageProviderSetting.Parse(
            configuration[CloudStorageProviderSetting.ConfigurationKey]
            ?? Environment.GetEnvironmentVariable(CloudStorageProviderSetting.EnvironmentVariable));

        switch (provider)
        {
            case CloudStorageProvider.Local:
                services.AddSingleton<ICloudFileStorage, LocalFileStorage>();
                AddLocalStagedContent(services);
                break;

            case CloudStorageProvider.AwsS3:
#if HONUA_EXCLUDE_AWS
                throw CreateUnavailableProviderException("AWS S3", "HonuaIncludeAws");
#else
                services.AddSingleton<ICloudFileStorage, AwsS3FileStorage>();
                services.AddSingleton<IStagedContentStore, AwsS3StagedContentStore>();
                break;
#endif

            case CloudStorageProvider.AzureBlob:
#if HONUA_EXCLUDE_AZURE
                throw CreateUnavailableProviderException("Azure Blob", "HonuaIncludeAzure");
#else
                services.AddSingleton<ICloudFileStorage, AzureBlobFileStorage>();
                break;
#endif

            default:
                throw new InvalidOperationException($"Unknown storage provider: {provider}");
        }

        // Register cleanup background service
        var enableCleanup = section.GetValue("EnableAutomaticCleanup", true);
        RegisterFileStorageCleanup(
            services,
            enableCleanup,
            Honua.Core.Features.ControlPlane.Abstractions.ControlPlaneTriggerModeResolver
                .ShouldHostInProcessTimers(configuration));

        return services;
    }

    private static void AddLocalStagedContent(IServiceCollection services)
    {
        services.AddSingleton<LocalStagedContentStore>();
        services.AddSingleton<IStagedContentStore>(provider => provider.GetRequiredService<LocalStagedContentStore>());
        services.AddSingleton<IStagedContentInventory>(provider => provider.GetRequiredService<LocalStagedContentStore>());
    }

    private static void RegisterFileStorageCleanup(
        IServiceCollection services,
        bool enableCleanup,
        bool hostInProcessTimer)
    {
        if (!enableCleanup)
        {
            return;
        }

        services.TryAddSingleton<FileStorageCleanupService>();
        services.AddSingleton<
            Honua.Core.Features.ControlPlane.Abstractions.IScheduledTickHandler,
            FileStorageCleanupScheduledTickHandler>();
        if (hostInProcessTimer)
        {
            services.AddHostedService(sp => sp.GetRequiredService<FileStorageCleanupService>());
        }
    }

    public static IServiceCollection AddCloudFileStorage(
        this IServiceCollection services,
        Action<CloudStorageOptions> configure)
    {
        RegisterUploadProgressStore(services);

        var options = new CloudStorageOptions();
        configure(options);
        ResolveCloudStorageSecrets(options);

        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));

        // Configure local storage options if using local provider
        if (options.Provider == CloudStorageProvider.Local && options.LocalStorage is not null)
        {
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options.LocalStorage));
        }
        else if (options.Provider == CloudStorageProvider.Local)
        {
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new LocalStorageOptions
            {
                // Path.Combine is safe here: Path.GetTempPath() is the OS temp directory and
                // "honua-storage" is a fixed relative literal, neither externally controlled.
                BasePath = Path.Join(Path.GetTempPath(), "honua-storage"),
                CreateDirectoryIfNotExists = true
            }));
        }

        switch (options.Provider)
        {
            case CloudStorageProvider.Local:
                services.AddSingleton<ICloudFileStorage, LocalFileStorage>();
                AddLocalStagedContent(services);
                break;

            case CloudStorageProvider.AwsS3:
#if HONUA_EXCLUDE_AWS
                throw CreateUnavailableProviderException("AWS S3", "HonuaIncludeAws");
#else
                services.AddSingleton<ICloudFileStorage, AwsS3FileStorage>();
                services.AddSingleton<IStagedContentStore, AwsS3StagedContentStore>();
                break;
#endif

            case CloudStorageProvider.AzureBlob:
#if HONUA_EXCLUDE_AZURE
                throw CreateUnavailableProviderException("Azure Blob", "HonuaIncludeAzure");
#else
                services.AddSingleton<ICloudFileStorage, AzureBlobFileStorage>();
                break;
#endif

            default:
                throw new InvalidOperationException($"Unknown storage provider: {options.Provider}");
        }

        // This Action-based overload has no IConfiguration to read the trigger mode from; it is the
        // programmatic/test composition path, which is always poll-style (in-process timer hosted).
        // The IConfiguration overload above is the production path that honors TriggerMode=Event.
        RegisterFileStorageCleanup(services, options.EnableAutomaticCleanup, hostInProcessTimer: true);

        return services;
    }

    private static void ResolveCloudStorageSecrets(CloudStorageOptions options)
    {
        if (options.AwsS3 != null)
        {
            options.AwsS3.AccessKeyId = SecretReferenceResolver.ResolveEnvironmentReference(
                options.AwsS3.AccessKeyId,
                "FileStorage:AwsS3:AccessKeyId");
            options.AwsS3.SecretAccessKey = SecretReferenceResolver.ResolveEnvironmentReference(
                options.AwsS3.SecretAccessKey,
                "FileStorage:AwsS3:SecretAccessKey");
        }

        if (options.AzureBlob is { } azureBlob)
        {
            azureBlob.ConnectionString = SecretReferenceResolver.ResolveEnvironmentReference(
                azureBlob.ConnectionString,
                "FileStorage:AzureBlob:ConnectionString") ?? string.Empty;
        }

    }

    private static void EnsureLocalStorageDefaults(CloudStorageOptions options, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(section);

        if (options.Provider != CloudStorageProvider.Local)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.LocalStorage?.BasePath))
        {
            return;
        }

        options.LocalStorage = new LocalStorageOptions
        {
            BasePath = section.GetValue("LocalStorage:BasePath", null as string)
                       ?? Path.Join(Path.GetTempPath(), "honua-storage"),
            CreateDirectoryIfNotExists = section.GetValue("LocalStorage:CreateDirectoryIfNotExists", true)
        };
    }

    private static void RegisterUploadProgressStore(IServiceCollection services)
    {
        services.AddSingleton<IUploadProgressStore>(serviceProvider =>
        {
            var universalStore = serviceProvider.GetService<IUniversalProgressStore>();
            if (universalStore != null)
            {
                return new UniversalUploadProgressStore(universalStore);
            }

            return new InMemoryUploadProgressStore();
        });
    }

    private static InvalidOperationException CreateUnavailableProviderException(
        string providerName,
        string includeProperty)
        => new(
            $"{providerName} file storage is not available in this Honua build. " +
            $"Rebuild with -p:{includeProperty}=true or use HonuaBuildProfile=full.");
}

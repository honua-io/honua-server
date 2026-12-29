// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Tiles;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

public static class TileExportRuntimeServiceCollectionExtensions
{
    public static IServiceCollection AddTileExportRuntime(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);

        services.TryAddScoped<ITileExportJobService>(static sp => new TileExportJobService(
            new TileExportJobServiceDependencies
            {
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                StorageOptions = sp.GetRequiredService<IOptions<CloudStorageOptions>>(),
                Logger = sp.GetRequiredService<ILogger<TileExportJobService>>(),
                JobStore = sp.GetService<IExecutionJobStore>(),
                JobQueue = sp.GetService<IJobQueue>(),
                Storage = sp.GetService<ICloudFileStorage>(),
                AdmissionEvaluator = sp.GetService<IExecutionAdmissionEvaluator>(),
                AdmissionCoordinator = sp.GetService<ExecutionAdmissionCoordinator>(),
                RbacOptions = sp.GetService<IOptions<RbacOptions>>(),
                TenantContext = sp.GetService<ITenantContext>(),
                PrincipalMembershipSource = sp.GetService<IPrincipalMembershipSource>(),
                SchemaContext = sp.GetService<ISchemaContext>(),
                LayerAccessAuthorizer = sp.GetService<ILayerAccessAuthorizer>(),
                MetadataGraphProvider = sp.GetService<IMetadataV2GraphProvider>(),
            }));

        // One coordinator per process, shared with geoprocessing when that module is also
        // composed (TryAddSingleton). It takes the shared lease when a lease store is composed;
        // without admission options SubmitAsync uses ProcessLocal.
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IConfigureOptions<ExecutionAdmissionOptions>)))
        {
            services.TryAddSingleton<ExecutionAdmissionCoordinator>();
        }

        // The executor is drained by the worker's JobExecutionService. Producers/fences resolve as
        // an IEnumerable so an executor with no registered producer for a plan fails that job
        // cleanly rather than blocking worker startup.
        services.AddSingleton<IJobExecutor, TileExportJobExecutor>();

        return services;
    }
}

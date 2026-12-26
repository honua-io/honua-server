// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Query;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static class FeatureServerServiceCollectionExtensions
{
    public static IServiceCollection AddFeatureServer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpContextAccessor();

        // GSR-default datum-transformation parity catalog (stateless, loaded once).
        services.TryAddSingleton<IDatumTransformationCatalog>(static _ => GeoServicesDatumTransformationCatalog.Create());

        services.AddScoped<PbfQueryFormatter>();
        services.AddScoped<QueryFormatter>();
        services.AddScoped<FeatureQueryValidator>();
        services.AddScoped<IGeometryValidator, GeometryValidator>();
        services.TryAddScoped<FeatureServerSpatialReferenceResolver>();
        services.AddScoped<IFeatureServerQueryServices, FeatureServerQueryServices>();
        services.AddScoped<IFeatureServerGeometryServices, FeatureServerGeometryServices>();
        services.TryAddScoped<IQueryProcessor, QueryProcessor>();
        services.TryAddScoped<IEditProcessor, EditProcessor>();
        services.TryAddScoped<IQueryParameterAdapter<GeoServicesQueryRequest>, GeoServicesQueryParameterAdapter>();
        services.TryAddScoped<IEditParameterAdapter<GeoServicesEditRequest>, GeoServicesEditParameterAdapter>();
        services.AddScoped<StreamingQueryFormatter>();
        services.AddScoped<IRelatedRecordsService, RelatedRecordsService>();
        services.AddScoped<FeatureServerQueryExecutor>();
        services.AddScoped<FeatureServerQueryDependencies>();
        services.AddScoped<FeatureServerQueryHandler>();
        services.AddScoped<IFeatureQueryDispatcher>(static serviceProvider =>
            serviceProvider.GetRequiredService<FeatureServerQueryHandler>());
        services.AddScoped<FeatureServerRelatedRecordsDependencies>();
        services.AddScoped<FeatureServerRelatedRecordsHandler>();
        // At-most-once applyEdits store. Reservations and receipts live in the shared reservation
        // store, which is the system database on a host that has one.
        services.TryAddSingleton<IIdempotencyReservationStore, InMemoryIdempotencyReservationStore>();
        services.TryAddSingleton(static serviceProvider => new IdempotencyPayloadStore(
            serviceProvider.GetRequiredService<IIdempotencyReservationStore>(),
            serviceProvider.GetService<Honua.Core.Features.FeatureStore.Abstractions.IFeatureEditIdempotencyReceipts>()));
        services.TryAddSingleton<IApplyEditsIdempotencyStore>(static serviceProvider =>
            new DistributedApplyEditsIdempotencyStore(
                serviceProvider.GetRequiredService<IdempotencyPayloadStore>(),
                serviceProvider.GetRequiredService<ILogger<DistributedApplyEditsIdempotencyStore>>(),
                DistributedApplyEditsIdempotencyStore.ReservationWindowFor(
                    serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Honua.Core.Configuration.LimitsOptions>>()
                        .Value.Connections.RequestTimeout)));

        // At-most-once synchronizeReplica uploads: same store and reservation semantics as applyEdits.
        // The reservation outlasts the configured request timeout so a slow upload is never overtaken
        // by its own retry.
        services.TryAddSingleton<DistributedReplicaUploadIdempotencyStore>(static serviceProvider =>
            new DistributedReplicaUploadIdempotencyStore(
                serviceProvider.GetRequiredService<IdempotencyPayloadStore>(),
                serviceProvider.GetRequiredService<ILogger<DistributedReplicaUploadIdempotencyStore>>(),
                DistributedReplicaUploadIdempotencyStore.ReservationWindowFor(
                    serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<Honua.Core.Configuration.LimitsOptions>>()
                        .Value.Connections.RequestTimeout)));

        // Collaborative-editing lock enforcement. Registered with TryAdd so a host
        // that also calls AddFeatureLockCollaboration shares the SAME singleton lease store
        // as the /collaboration/feature-locks endpoints — a lease handed out there and the
        // guard consulted here must see one store, or enforcement would silently no-op.
        services.TryAddSingleton<IFeatureLockService, InMemoryFeatureLockService>();
        services.TryAddSingleton<IFeatureEditGuard, FeatureEditGuard>();

        services.AddScoped<FeatureServerEditsDependencies>();
        services.AddScoped<FeatureServerEditsHandler>();

        // Disconnected-sync conflict resolution writes the resolved feature state through the same
        // shared applyEdits pipeline as any other edit. Registering it here — rather than in
        // the admin slice — keeps the admin conflict-review surface protocol-neutral: it depends on the
        // canonical IReplicaConflictResolutionApplier abstraction and reports resolutions that need a
        // write as not-supported on hosts without a replica-capable protocol adapter.
        services.TryAddScoped<IReplicaConflictResolutionApplier, FeatureServerReplicaConflictResolutionApplier>();

        return services;
    }
}

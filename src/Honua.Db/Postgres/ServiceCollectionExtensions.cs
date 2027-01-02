// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net.Http;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.AnalysisContent.Abstractions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Attachments.Services;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Mobile.FieldCollection.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Admin;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Db.Postgres.Features.AnalysisContent;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Forms;
using Honua.Db.Postgres.Features.Geometry;
using Honua.Db.Postgres.Features.GeometryService;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Db.Postgres.Features.HealthCheck;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Infrastructure.Crs;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Infrastructure.Monitoring;
using Honua.Db.Postgres.Features.Infrastructure.Transforms;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Metadata;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.Mobile.FieldCollection;
using Honua.Db.Postgres.Features.Observability;
using Honua.Db.Postgres.Features.Raster;
using Honua.Db.Postgres.Features.Security;
using Honua.Db.Postgres.Features.Share;
using Honua.Db.Postgres.Features.StagedUploads;
using Honua.Db.Postgres.Features.Styling;
using Honua.Db.Postgres.Queries.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Db.Postgres;

internal static partial class ServiceCollectionExtensions
{
    internal static IServiceCollection AddPostgreSqlServices(
        this IServiceCollection services,
        IConfiguration configuration,
        PostgresCoreSchemaMigrationManifest coreSchemaMigrations)
    {
        ArgumentNullException.ThrowIfNull(coreSchemaMigrations);

        // Request-scoped schema mode is required by per-test schema headers AND by
        // schema-per-tenant routing; both share the same SET search_path mechanism.
        var schemaHeadersEnabled = Honua.Core.Configuration.RequestScopedSchemaConfiguration.IsEnabled(configuration);
        var connectionLimits = PostgresDataSourceFactory.ResolveConnectionLimits(configuration);

        var defaultSchema = configuration["Database:Schema"];
        var sessionSettingsMode = Honua.Core.Configuration.DatabaseSessionSettingsOptions.ResolveMode(configuration);
        var schemaConfiguration = PostgresSchemaConfiguration.FromConfiguration(configuration);
        services.TryAddSingleton(schemaConfiguration);

        // Import and publish paths hold session advisory locks. Behind RDS Proxy those pin the
        // proxy session, and a frozen Lambda never prunes its pool, so on Lambda they run on
        // unpooled connections; long-lived hosts keep their pools.
        var sessionLockConnections = PostgresSessionLockConnections.ForPrimaryDataSource(
            Honua.Core.Features.ControlPlane.Abstractions.ControlPlaneEventHandlerHost.IsLambda(configuration),
            connectionLimits,
            schemaHeadersEnabled,
            defaultSchema,
            sessionSettingsMode);
        // Registered as options: the policy is derived from configuration only, and the import and
        // publish services are at their collaborator budget.
        services.TryAddSingleton<Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>>(
            Microsoft.Extensions.Options.Options.Create(sessionLockConnections));

        // Register concurrency gate as singleton — shared across all scoped providers.
        // Factory form so the DI container tracks the IDisposable for shutdown disposal.
        services.TryAddSingleton(_ => new QueryConcurrencyGate(connectionLimits));
        // Expose the same singleton through the runtime-tunable admission seam so
        // control-plane ops actions can transiently tune bounded admission without a
        // restart (the value reverts to the configured limits on restart).
        services.TryAddSingleton<Honua.Core.Features.Infrastructure.Abstractions.IRuntimeTunableAdmissionGate>(
            sp => sp.GetRequiredService<QueryConcurrencyGate>());

        // Singleton cache that resolves the connection string / secret exactly once.
        // Scoped factories must await ResolvedConnectionStringTask instead of calling the
        // blocking ResolveConnectionString helper so that thread-pool threads are never
        // blocked on a cloud secret call (AWS Secrets Manager / Azure Key Vault).
        services.TryAddSingleton(serviceProvider =>
        {
            var rawConnectionString = configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(rawConnectionString))
            {
                throw new InvalidOperationException("DefaultConnection connection string is required for PostgreSQL services");
            }
            var resolver = serviceProvider.GetService<IConnectionSecretResolver>();
            return new PostgresConnectionStringCache(rawConnectionString, resolver);
        });

        services.TryAddSingleton<NpgsqlDataSource>(serviceProvider =>
        {
            // The NpgsqlDataSource singleton is created at startup (before requests).
            // Block here is acceptable: this is a one-time startup cost on the
            // dedicated startup thread, not the request thread pool.
            var connectionString = serviceProvider.GetRequiredService<PostgresConnectionStringCache>()
                .ResolvedConnectionStringTask
                .GetAwaiter()
                .GetResult();
            return PostgresDataSourceFactory.Create(
                connectionString, schemaHeadersEnabled, connectionLimits, defaultSchema, sessionSettingsMode);
        });

        // Database:SessionSettings:Mode: `connection` (default) sets the
        // session timeouts/search_path on every physical connection; `role-defaults` issues no
        // session SET so RDS Proxy can multiplex, and a one-shot startup check warns with the
        // ALTER ROLE statements when the role defaults are missing. An unrecognized value fails
        // the host at startup (the factory itself falls back to `connection`).
        services.AddOptions<Honua.Core.Configuration.DatabaseSessionSettingsOptions>()
            .Bind(configuration.GetSection(Honua.Core.Configuration.DatabaseSessionSettingsOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            Microsoft.Extensions.Options.IValidateOptions<Honua.Core.Configuration.DatabaseSessionSettingsOptions>,
            Honua.Core.Configuration.DatabaseSessionSettingsOptionsValidator>());
        services.TryAddSingleton(new Honua.Core.Features.Infrastructure.Health.DatabaseSessionSettingsState(sessionSettingsMode));
        if (sessionSettingsMode == Honua.Core.Configuration.DatabaseSessionSettingsMode.RoleDefaults)
        {
            services.AddHostedService(serviceProvider => new PostgresSessionSettingsVerificationService(
                () => serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                connectionLimits,
                defaultSchema,
                serviceProvider.GetRequiredService<Honua.Core.Features.Infrastructure.Health.DatabaseSessionSettingsState>(),
                serviceProvider.GetRequiredService<ILogger<PostgresSessionSettingsVerificationService>>()));
        }

        // Lets a per-invocation host (the control-plane event-handler Lambdas) close its pooled
        // connections before the instance is frozen; long-lived hosts never call it.
        services.TryAddSingleton<IDatabaseConnectionReleaser, PostgresDatabaseConnectionReleaser>();

        // Catalog honua-layer DAG sink capability. Registered only here, with the
        // Postgres provider, so the sink.honua-layer executor can load into a named catalog
        // layer via the catalog NpgsqlDataSource. Absent in lean deployments, where the
        // executor fails the node closed with a clear message.
        services.TryAddScoped<Honua.Core.Features.Geoprocessing.Abstractions.IFeatureLayerCopyService>(
            serviceProvider => new Features.Geoprocessing.PostgresFeatureLayerCopyService(new Features.Geoprocessing.FeatureLayerCopyServices
            {
                Router = serviceProvider.GetRequiredService<FeatureProviderQueryRouter>(),
                Connections = serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                Metadata = serviceProvider.GetRequiredService<IMetadataV2GraphStore>(),
                Publisher = serviceProvider.GetRequiredService<ILayerPublishingService>(),
                FieldMasks = serviceProvider.GetService<Honua.Core.Features.Authorization.Abstractions.IFieldMaskSource>(),
                RlsPolicies = serviceProvider.GetService<Honua.Core.Features.Authorization.Abstractions.IRlsPolicyStore>(),
                FieldMaskPolicies = serviceProvider.GetService<Honua.Core.Features.Authorization.Abstractions.IFieldMaskPolicyStore>(),
            }));
        services.TryAddSingleton<Honua.Core.Features.Geoprocessing.Abstractions.IHonuaLayerSink>(
            serviceProvider => new Features.Geoprocessing.PostgresHonuaLayerSink(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                serviceProvider.GetRequiredService<PostgresSchemaConfiguration>()));

        services.TryAddScoped(serviceProvider => new PostgresWorkspaceStore(
            serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), defaultSchema,
            serviceProvider.GetService<TimeProvider>()));
        services.TryAddScoped<IWorkspaceStore>(serviceProvider => serviceProvider.GetRequiredService<PostgresWorkspaceStore>());
        services.TryAddScoped<IArtifactStore>(serviceProvider => serviceProvider.GetRequiredService<PostgresWorkspaceStore>());

        // Register refactored feature store implementation
        services.AddRefactoredFeatureStore(configuration["Database:Schema"],
            PostgresFeaturePlannerOptions.FromConfiguration(configuration));
        services.TryAddScoped<IFeatureDataProviderRegistry>(serviceProvider =>
            new FeatureDataProviderRegistry(serviceProvider.GetServices<IFeatureDataProvider>()));
        services.TryAddScoped(serviceProvider =>
            new FeatureProviderQueryRouter(
                serviceProvider.GetRequiredService<ISecureConnectionRegistry>(),
                serviceProvider.GetRequiredService<IFeatureDataProviderRegistry>(),
                DataProviderNames.Postgis));

        // Register raster store implementation
        services.AddOptions<PostgresRasterStatisticsOptions>()
            .Bind(configuration.GetSection(PostgresRasterStatisticsOptions.SectionName))
            .Validate(
                static options => options.MaxDenseSampleSlots is >= 1 and <= PostgresRasterStatisticsOptions.MaximumDenseSampleSlots,
                $"{PostgresRasterStatisticsOptions.SectionName}:MaxDenseSampleSlots must be between 1 and {PostgresRasterStatisticsOptions.MaximumDenseSampleSlots}.")
            .ValidateOnStart();
        services.AddPostgresRasterStore(configuration["Database:Schema"]);

        // Register alert persistence services
        services.AddScoped<IAlertChangeReader>(static serviceProvider => new PostgresAlertChangeReader(
            serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
            new LayerReadCommittedSnapshotPolicy(LayerReadSecurityResolver.FromServices(serviceProvider)),
            serviceProvider.GetRequiredService<IChangeTracker>()));
        // One scoped store serves admission and the spend notice outboxes.
        services.AddScoped(provider => new Features.Security.Admission.PostgresAiExecutionAdmissionStore(
            provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), configuration["Database:Schema"]));
        services.AddScoped<Honua.Core.Features.Security.Admission.IAiExecutionAdmissionStore>(static provider =>
            provider.GetRequiredService<Features.Security.Admission.PostgresAiExecutionAdmissionStore>());
        services.AddScoped<Honua.Core.Features.Security.Admission.IAiMonthlyActorNoticeStore>(static provider =>
            provider.GetRequiredService<Features.Security.Admission.PostgresAiExecutionAdmissionStore>());
        services.AddScoped<Honua.Core.Features.Security.Admission.IAiIncidentNoticeStore>(static provider =>
            provider.GetRequiredService<Features.Security.Admission.PostgresAiExecutionAdmissionStore>());

        services.AddScoped<IAlertRuleRepository, PostgresAlertRuleRepository>();
        services.AddScoped<IAlertStateStore, PostgresAlertStateStore>();
        services.AddScoped<IAlertEventStore, PostgresAlertEventStore>();
        services.AddScoped<IAlertDispatchStore, PostgresAlertDispatchStore>();
        services.AddScoped<IAlertChannelDeliveryStateStore, PostgresAlertChannelDeliveryStateStore>();
        services.AddScoped<IAlertOutboxWriter, PostgresAlertOutboxWriter>();
        services.AddScoped<IAlertCheckpointStore, PostgresAlertCheckpointStore>();
        services.AddScoped<IAlertAdminStore, PostgresAlertAdminStore>();
        services.AddScoped<IAlertMutationExecutor, PostgresAlertMutationExecutor>();
        services.AddScoped<IAlertEventQuery, PostgresAlertEventQuery>();
        services.AddScoped<IAlertLifecycleStore, PostgresAlertLifecycleStore>();
        services.AddScoped<IAlertAuditOutbox, PostgresAlertAuditOutbox>();

        // OGC SensorThings API entity store
        services.AddScoped<Honua.Core.Features.SensorThings.Abstractions.ISensorThingsEntityStore>(
            serviceProvider => new Honua.Db.Postgres.Features.SensorThings.PostgresObservationStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetRequiredService<IDatabaseSchemaGuard>(),
                serviceProvider.GetRequiredService<PostgresCoreSchemaMigrationManifest>(),
                configuration["Database:Schema"],
                serviceProvider.GetService<ISchemaContext>(),
                serviceProvider.GetRequiredService<IConfiguration>(),
                serviceProvider.GetService<Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext>()));

        // Console Operate read APIs and tamper-evidence audit services
        AddAuditLogServices(services, configuration);
        services.AddScoped<IInvestigationStore, PostgresInvestigationStore>();

        // Persisted ops-health rollup store. These tables are resident in honua regardless
        // of Database:Schema; consumers resolve it as optional on non-Postgres deployments.
        services.AddScoped<IOpsHealthRollupStore>(serviceProvider =>
            new PostgresOpsHealthRollupStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));
        services.AddScoped<ILayerUsageStore>(serviceProvider =>
            new PostgresLayerUsageStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"]));
        services.AddScoped<IRecentServerObservabilityStore>(serviceProvider =>
            new PostgresRecentServerObservabilityStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"]));
        AddOpsIncidentServices(services, configuration);
        services.AddScoped<IOpsAutonomyPolicyStore>(serviceProvider =>
            new PostgresOpsAutonomyPolicyStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetService<IAuditLog>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));
        services.AddScoped<IShareExportStore>(serviceProvider =>
            new PostgresShareExportStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));
        services.AddScoped<IShareTrafficStore>(serviceProvider =>
            new PostgresShareTrafficStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        // Register database performance metrics provider
        services.AddScoped<IDatabasePerformanceMetricsProvider, PostgresDatabasePerformanceMetricsProvider>();

        // Register H3 capability checker (scoped to access scoped IDatabaseConnectionProvider;
        // the result is cached statically after the first successful check, assuming single-database deployment)
        services.AddScoped<IH3CapabilityChecker, PostgresH3CapabilityChecker>();

        // Attachment writes span object storage and the metadata table with no shared
        // transaction, so the compensating paths need somewhere to report an object that
        // outlived its row. TryAdd so a host can substitute a durable ledger.
        services.TryAddSingleton<IAttachmentOrphanLedger, LoggingAttachmentOrphanLedger>();

        // Register the attachment store against the same metadata schema as canonical migrations.
        // An explicit override must resolve to the same physical family as canonical migrations.
        // Feature deletes resolve IFeatureAttachmentCleanup from this same instance so attachment
        // rows share the feature transaction. Object storage stays optional here:
        // a host that registered ICloudFileStorage wins, and a database-only host can still
        // resolve the feature store. Blob operations require storage when they run.
        services.AddScoped(serviceProvider =>
            new PostgresAttachmentStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetService<ICloudFileStorage>(),
                serviceProvider.GetRequiredService<ILogger<PostgresAttachmentStore>>(),
                schemaName: string.IsNullOrWhiteSpace(configuration["Attachments:Schema"])
                    ? schemaConfiguration.MetadataSchema
                    : configuration["Attachments:Schema"],
                orphanLedger: serviceProvider.GetRequiredService<IAttachmentOrphanLedger>(),
                attachmentLimits: serviceProvider.GetService<IOptions<LimitsOptions>>()?.Value.Attachments
                    ?? new AttachmentLimits(),
                migrationContract: coreSchemaMigrations.Attachments,
                schemaOptions: new AttachmentStoreSchemaOptions(
                    schemaConfiguration.MetadataSchema,
                    serviceProvider.GetService<ISchemaContext>()?.CurrentSchema ?? configuration["Database:Schema"])));
        AddAttachmentUploadServices(services, configuration, schemaConfiguration);
        AddStagedUploadStores(services, schemaConfiguration);

        services.AddScoped<ILayerFieldConfigurationStore, PostgresLayerFieldConfigurationStore>();
        services.AddScoped<ILayerTableIntrospectionService, PostgresLayerTableIntrospectionService>();

        // Register FieldCollection mobile sync store
        services.AddScoped<IFieldCollectionSyncStore, PostgresFieldCollectionSyncStore>();

        // Register Forms package store
        services.AddScoped<IFormPackageStore, PostgresFormPackageStore>();

        RegisterAssetStores(services, configuration);

        // Register back-office field review store
        services.AddScoped<Honua.Core.Features.FieldWorkflows.Review.IFieldReviewStore,
            Features.FieldWorkflows.PostgresFieldReviewStore>();

        // Register back-office field export store
        services.AddScoped<Honua.Core.Features.FieldWorkflows.Export.IFieldExportStore,
            Features.FieldWorkflows.PostgresFieldExportStore>();

        // Register Metadata v2 graph store (Postgres-backed JSONB + sidecar indexes)
        var metadataEnvironment = configuration["Metadata:Environment"] ?? configuration["Environment"] ?? "default";

        // Shared, per-instance snapshot cache (idempotent registration) so repeated catalog reads
        // reuse one materialized snapshot instead of re-reading the full catalog document on every
        // MCP tool call / REST/OGC metadata resolution. (mcp A2 hot-path caching.)
        services.AddMetadataV2GraphSnapshotCache();

        services.AddScoped<IMetadataV2GraphStore>(serviceProvider =>
            new Features.Metadata.PostgresMetadataV2GraphStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                metadataEnvironment,
                serviceProvider.GetRequiredService<IDatabaseSchemaGuard>(),
                configuration["Database:Schema"],
                serviceProvider.GetRequiredService<IMetadataV2GraphCacheInvalidator>())
            {
                ActorProvider = serviceProvider.GetService<IMetadataActorProvider>(),
                GenerationRefresher = serviceProvider.GetService<IConfigurationGenerationRefresher>(),
                ManagedFeatureSchema = ResolveManagedFeatureSchema(serviceProvider, configuration),
            });

        // A host that replaces or decorates IMetadataV2GraphStore has no activation journal: the watch
        // store resolves to null there, so the watcher idles and its findings source reports notConfigured.
        services.AddScoped<ICatalogActivationWatchStore>(serviceProvider =>
            (serviceProvider.GetRequiredService<IMetadataV2GraphStore>() as ICatalogActivationWatchStore)!);
        services.AddScoped<IMetadataFieldHistoryStore>(serviceProvider =>
            (serviceProvider.GetRequiredService<IMetadataV2GraphStore>() as IMetadataFieldHistoryStore)!);

        // The read surface is the cached path; the write surface (IMetadataV2GraphStore) stays the
        // raw store so read-modify-write publish paths always load a fresh persisted snapshot.
        // Cache-miss loads are shared across callers and outlive a cancelled initiator, so they
        // resolve the store from their own scope instead of the initiating request's. The snapshot is
        // keyed by the configuration generation, which each task polls, so another task's change is
        // seen without reading the catalog on every request.
        services.AddScoped<IMetadataV2GraphProvider>(serviceProvider =>
        {
            var store = serviceProvider.GetRequiredService<IMetadataV2GraphStore>();
            var cache = serviceProvider.GetRequiredService<MetadataV2GraphSnapshotCache>();
            return new CachingMetadataV2GraphProvider(
                store,
                cache,
                new MetadataV2GraphCacheConfiguration
                {
                    Environment = metadataEnvironment,
                    LoadScopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                    ResolveLoader = static loadScope => loadScope.GetRequiredService<IMetadataV2GraphStore>(),
                    GenerationSource = serviceProvider.GetService<IConfigurationGenerationSource>(),
                    RevisionLagTracker = serviceProvider.GetService<Honua.Core.Features.Infrastructure.Monitoring.CatalogRevisionLagTracker>(),
                    ManagedFeatureSchema = ResolveManagedFeatureSchema(serviceProvider, configuration)
                });
        });
        // Legacy V1 catalog -> Metadata v2 graph projector. Lets compat
        // seeding paths (cloud-demo reset/startup) project freshly-seeded legacy services
        // into the active graph store so the v2 read paths resolve them.
        services.AddScoped<IMetadataV2LegacyCatalogProjector>(serviceProvider =>
            new Features.Metadata.PostgresMetadataV2LegacyCatalogProjector(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Metadata:Environment"] ?? configuration["Environment"] ?? "default",
                configuration["Database:Schema"]));
        services.AddScoped<IMetadataV2EnvironmentSnapshotReader>(serviceProvider =>
            new Features.Metadata.PostgresMetadataV2EnvironmentSnapshotReader(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"])
            {
                ManagedFeatureSchema = ResolveManagedFeatureSchema(serviceProvider, configuration)
            });
        services.AddScoped<IMetadataReleasePackageStore>(serviceProvider =>
            new Features.Metadata.PostgresMetadataReleasePackageStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetRequiredService<IDatabaseSchemaGuard>(),
                configuration["Database:Schema"]));
        // The analysis content tables are created in honua whatever Database:Schema names.
        services.AddScoped<IAnalysisContentStore>(serviceProvider =>
            new PostgresAnalysisContentStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                tenantContext: serviceProvider.GetService<Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext>()));

        // Durable workflow package drafts, versions, and publications.
        // Replaces the in-memory store when PostGIS is composed, including the test host
        // which registers that store before AddPostgreSqlServices runs.
        services.RemoveAll<IWorkflowPackageStore>();
        services.AddScoped<IWorkflowPackageStore>(serviceProvider =>
            new Features.WorkflowPackages.PostgresWorkflowPackageStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"]));

        // Register Postgres-backed content publication registry. Durable storage
        // wins over the in-memory default registered by AddContentPublishingServices.
        services.AddScoped<Honua.Core.Features.Publishing.Content.Abstractions.IContentPublicationStore>(serviceProvider =>
            new Features.Publishing.PostgresContentPublicationStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"]));

        // Canonical promotion lifecycle stores. Their presence causes the
        // server composition's existing honesty gate to advertise the hosted
        // published-service/deployment/map/app MCP resources on Postgres profiles.
        services.AddSingleton<IPublishedServiceStore>(serviceProvider =>
            new Features.Publishing.PostgresPublishedServiceStore(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                configuration["Database:Schema"]));
        services.AddSingleton<IDeploymentStore>(serviceProvider =>
            new Features.Publishing.PostgresDeploymentStore(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                configuration["Database:Schema"]));

        services.AddSingleton<Honua.Core.Features.ObjectStorage.IObjectStorageConnectionStore>(serviceProvider =>
            new Features.Security.PostgresObjectStorageConnectionStore(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                configuration["Database:Schema"]));

        // Register Postgres-backed RBAC role/permission store. Durable
        // storage wins over the in-memory default registered in Program.cs, so
        // roles, per-operation grants, and memberships survive restart and are
        // shared across scaled nodes. rbac_roles and rbac_role_permissions stay resident
        // in honua while managed_user_roles follows Database:Schema.
        services.AddScoped<Honua.Core.Features.Authorization.Abstractions.IRoleStore>(serviceProvider =>
            new Features.Authorization.PostgresRoleStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"],
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        // Register the Postgres-backed durable managed-user + SCIM provisioning stores.
        // Durable storage wins over the in-memory defaults registered later in
        // Program.cs (ControlPlaneIamDefaults uses TryAdd), so managed-identity membership
        // — SCIM provisioning, role assignment, deactivation — survives restart and is
        // shared across scaled nodes; ManagedUserPrincipalMembershipSource misses become
        // authoritative for the deferred-lane fail-closed control. The
        // concrete store is registered once and projected onto both user contracts so the
        // admin and SCIM surfaces operate over the same record set. Singleton (over the
        // singleton NpgsqlDataSource, like the promotion stores) because the singleton
        // ManagedUserPrincipalMembershipSource captures IUserStore.
        services.AddSingleton(serviceProvider =>
            new Features.Identity.PostgresUserStore(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                configuration["Database:Schema"]));
        services.AddSingleton<Honua.Core.Features.Identity.Abstractions.IUserStore>(static serviceProvider =>
            serviceProvider.GetRequiredService<Features.Identity.PostgresUserStore>());
        services.AddSingleton<Honua.Core.Features.Identity.Abstractions.IScimUserStore>(static serviceProvider =>
            serviceProvider.GetRequiredService<Features.Identity.PostgresUserStore>());
        services.AddSingleton<Honua.Core.Features.Identity.Abstractions.IScimGroupStore>(serviceProvider =>
            new Features.Identity.PostgresScimGroupStore(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                configuration["Database:Schema"]));

        // Register Postgres-backed row-level security policy store.
        // Backs IRlsPolicyStore so per-layer row-visibility policies are durable and
        // shared across scaled nodes; resolved per-request and AND-ed into queries.
        // rbac_rls_policies is resident in honua regardless of Database:Schema.
        services.AddScoped<Honua.Core.Features.Authorization.Abstractions.IRlsPolicyStore>(serviceProvider =>
            new Features.Authorization.PostgresRlsPolicyStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        // Register Postgres-backed field-level security (column masking) policy store.
        // Backs IFieldMaskPolicyStore so per-layer attribute-masking policies are
        // durable and shared across scaled nodes; resolved per-request and dropped from
        // query output at the shared projection seam.
        // rbac_field_mask_policies is resident in honua regardless of Database:Schema.
        services.AddScoped<Honua.Core.Features.Authorization.Abstractions.IFieldMaskPolicyStore>(serviceProvider =>
            new Features.Authorization.PostgresFieldMaskPolicyStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        // Register layer style catalog for MapLibre/GeoServices styling.
        // styles, layer_style_refs, and rbac_rls_policies stay resident in honua while layers follows Database:Schema.
        services.AddScoped<ILayerStyleCatalog>(serviceProvider =>
            new PostgresLayerStyleCatalog(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"],
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        // Register the independent, styleId-keyed style catalog (ADR-0048 Phase 2).
        // styles and layer_style_refs stay resident in honua while layers follows Database:Schema.
        services.AddScoped<IStyleCatalog>(serviceProvider =>
            new PostgresStyleCatalog(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                configuration["Database:Schema"],
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        services.AddScoped<IStyleSaveLock>(serviceProvider =>
            new PostgresAdvisorySaveLock(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                new AdvisorySaveLockScope(
                    PostgresAdvisorySaveLock.StyleSaveScope,
                    configuration["Database:Schema"],
                    StyleSaveLockWaitMilliseconds(serviceProvider.GetRequiredService<IConfiguration>()))));

        // Reconciles Type=Style graph resources + StyleResourceIds with the style catalog
        services.AddScoped<IMetadataV2StyleGraphSync, Features.Metadata.PostgresMetadataV2StyleGraphSync>();

        // Register field profiling service for style suggestions
        services.AddScoped<IFieldProfilingService>(serviceProvider =>
            new PostgresFieldProfilingService(
                new(
                    serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                    LayerReadSecurityResolver.FromServices(serviceProvider),
                    serviceProvider.GetService<ISchemaContext>()?.CurrentSchema ?? configuration["Database:Schema"]),
                serviceProvider.GetRequiredService<ILogger<PostgresFieldProfilingService>>()));

        AddTableDiscoveryServices(services, configuration);

        // Register layer publishing implementation
        // Snapshot copies of large imported tables need a longer, explicit budget than ordinary
        // queries; out-of-range values fail at startup rather than on the first publication.
        services.AddOptions<LayerPublishingOptions>()
            .Bind(configuration.GetSection(LayerPublishingOptions.SectionName))
            .Validate(
                static options => LayerPublishingOptions.IsValidMaterializationTimeout(options.MaterializationTimeoutSeconds),
                $"{LayerPublishingOptions.SectionName}:MaterializationTimeoutSeconds must be between 1 and {LayerPublishingOptions.MaximumMaterializationTimeoutSeconds}.")
            .Validate(
                static options => LayerPublishingOptions.IsValidAsyncPublishRowThreshold(options.AsyncPublishRowThreshold),
                $"{LayerPublishingOptions.SectionName}:AsyncPublishRowThreshold must be zero or greater.")
            .Validate(
                static options => options.HasValidAsyncMaterializationTimeoutCeiling(),
                $"{LayerPublishingOptions.SectionName}:AsyncMaterializationTimeoutCeilingSeconds must be at least MaterializationTimeoutSeconds and at most {LayerPublishingOptions.MaximumAsyncMaterializationTimeoutCeilingSeconds}.")
            .Validate(
                static options => LayerPublishingOptions.IsValidMaterializationBatchSize(options.MaterializationBatchSize),
                $"{LayerPublishingOptions.SectionName}:MaterializationBatchSize must be at least 1.")
            .Validate(
                static options => options.ValidationSampleRows >= 1,
                $"{LayerPublishingOptions.SectionName}:ValidationSampleRows must be at least 1.")
            .Validate(
                static options => LayerPublishingOptions.IsValidMaterializationTimeout(options.ValidationTimeoutSeconds),
                $"{LayerPublishingOptions.SectionName}:ValidationTimeoutSeconds must be between 1 and {LayerPublishingOptions.MaximumMaterializationTimeoutSeconds}.")
            .ValidateOnStart();
        services.AddScoped(serviceProvider =>
            new PostgreSqlLayerPublishingService(
                serviceProvider.GetRequiredService<ITableDiscoveryService>(),
                serviceProvider.GetRequiredService<IMetadataV2GraphStore>(),
                serviceProvider.GetRequiredService<ILogger<PostgreSqlLayerPublishingService>>(),
                configuration["Database:Schema"],
                serviceProvider.GetService<IStyleCatalog>(),
                serviceProvider.GetService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<LayerPublishingOptions>>().Value,
                serviceProvider.GetService<Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext>(),
                serviceProvider.GetRequiredService<PostgresSchemaConfiguration>(),
                serviceProvider.GetService<ISchemaContext>(),
                serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>>())
            {
                ServingRules = serviceProvider.GetServices<ILayerServingRule>()
            });
        services.AddScoped<ILayerPublishingService>(static serviceProvider =>
            serviceProvider.GetRequiredService<PostgreSqlLayerPublishingService>());
        services.AddScoped<ILayerStatusWriter>(static serviceProvider =>
            serviceProvider.GetRequiredService<PostgreSqlLayerPublishingService>());

        services.AddScoped<AbandonedLayerCopyMaintenance>();
        if (!Honua.Core.Features.ControlPlane.Abstractions.ControlPlaneEventHandlerHost.IsEventHandler(configuration))
        {
            services.AddHostedService<AbandonedLayerCopyMaintenanceService>();
        }

        services.AddScoped<IImportedTableDeletionService>(serviceProvider =>
            new PostgresImportedTableDeletionService(
                serviceProvider.GetRequiredService<PostgresSchemaConfiguration>(), serviceProvider.GetService<ISchemaContext>()));

        // Register health checker
        services.AddScoped<IDatabaseHealthChecker, PostgresDatabaseHealthChecker>();

        // The schema guard, migration runner, migration-safety options and PostGIS preflight are
        // registered by the same method the migrate-only host uses, so both entry points run one
        // migration path with the same gates.
        services.AddPostgresMigrationServices(configuration, coreSchemaMigrations);

        // Register topology validator for geometry operations
        services.AddScoped<IGeometryTopologyValidator, PostgresGeometryTopologyValidator>();

        // Register geometry operation service for buffer/simplify/project
        services.AddScoped<IGeometryOperationService, PostgresGeometryOperationService>();

        // Register SQL dialect (identifier quoting / parameter prefix)
        services.AddSingleton<ISqlDialect>(PostgresSqlDialect.Instance);

        // Register SQL filter translator
        services.AddScoped<ISqlFilterTranslator>(_ => new PostgresSqlFilterTranslator(
            useJsonAttributes: true,
            attributesColumn: "attributes",
            geometryColumn: "geometry",
            primaryKeyColumn: "objectid"));

        // PERFORMANCE OPTIMIZATION: Register query cache configuration
        services.Configure<QueryCacheOptions>(configuration.GetSection("Database:QueryCache"));
        if (schemaHeadersEnabled)
        {
            services.Configure<QueryCacheOptions>(options => options.EnableAutomaticCaching = false);
        }

        // PERFORMANCE OPTIMIZATION: Register prepared statement cache as singleton
        // Singleton ensures cache persistence across requests for optimal performance
        services.AddSingleton<PreparedStatementCache>();
        services.AddSingleton<IPreparedStatementCacheStatisticsProvider>(serviceProvider =>
            serviceProvider.GetRequiredService<PreparedStatementCache>());

        // Pre-prepares known frequently-used queries. A control-plane event Lambda has a
        // pool of 2 and is frozen between EventBridge invocations; this warmup opens a
        // connection on every thaw and was timing out behind RDS Proxy.
        if (!Honua.Core.Features.ControlPlane.Abstractions.ControlPlaneEventHandlerHost.IsEventHandler(configuration))
        {
            services.AddHostedService<HighFrequencyQueryPreparationService>();
        }

        // Register enhanced database connection provider with prepared statement caching
        // Keep construction behind a factory so DB-less hosts can remove the public
        // provider/data source without activating this otherwise-unused concrete alias.
        var connectionStringDefaultSchema =
            sessionSettingsMode == Honua.Core.Configuration.DatabaseSessionSettingsMode.RoleDefaults
                ? null
                : PostgresDataSourceFactory.ResolveSearchPathSchema(schemaHeadersEnabled, defaultSchema);
        services.AddScoped<CachingDatabaseConnectionProvider>(provider =>
            new CachingDatabaseConnectionProvider(
                provider.GetRequiredService<NpgsqlDataSource>(),
                provider.GetRequiredService<ILogger<CachingDatabaseConnectionProvider>>(),
                provider.GetService<ISchemaContext>(),
                provider.GetService<IActiveDbConnectionTracker>(),
                provider.GetService<QueryConcurrencyGate>(),
                provider.GetService<ConnectionPoolMetrics>())
            {
                ConnectionStringDefaultSchema = connectionStringDefaultSchema
            });
        services.AddScoped<IDatabaseConnectionProvider>(provider =>
            provider.GetRequiredService<CachingDatabaseConnectionProvider>());

        // Provider-internal ADO.NET escape hatch (ADR 0046): forwards to whatever
        // IDatabaseConnectionProvider resolves to at runtime so secure-connection
        // decoration (UseSecureConnectionProvider) is honoured transparently.
        // Uses GetService (nullable) so DB-less / mocked test hosts that strip the
        // IDatabaseConnectionProvider mapping degrade to a null base provider instead
        // of throwing while the secure decorator is being constructed. When the base
        // IS wired we keep the original hard cast so a wrong registration surfaces as a
        // failure instead of silently degrading the real DB path to a null provider.
        services.AddScoped<IAdoNetDatabaseConnectionProvider>(serviceProvider =>
        {
            var baseProvider = serviceProvider.GetService<IDatabaseConnectionProvider>();
            return baseProvider is null ? null! : (IAdoNetDatabaseConnectionProvider)baseProvider;
        });

        // Register the audit-C3 session abstraction alongside the legacy provider.
        // Consumers migrate from IDatabaseConnectionProvider to IDatabaseSessionFactory
        // tranche-by-tranche (see ADR 0046).
        services.AddScoped<IDatabaseSessionFactory>(serviceProvider =>
            new Features.Infrastructure.Session.PostgresDatabaseSessionFactory(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>()));

        // Register CRS detection service
        services.AddScoped<ICrsDetectionService>(serviceProvider =>
            new CrsDetectionService(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger<CrsDetectionService>()));
        services.AddScoped<PostgresCrsRegistryCache>();
        services.AddScoped<ICrsRegistry, PostgresCrsRegistry>();
        services.AddScoped<ICoordinateTransformService, PostGisCoordinateTransformService>();

        // One node warms the CRS cache, elected on a lease row when the host has a system database.
        services.AddSingleton<IDistributedLeaderElection>(serviceProvider =>
            serviceProvider.GetService<Honua.Core.Features.Infrastructure.Coordination.ILeaseStore>() is { } leases
                ? new Honua.Core.Features.Infrastructure.Coordination.LeaseLeaderElection(
                    leases, "crs-warmup", Honua.Core.Features.Infrastructure.Coordination.LeaseLeaderElection.DefaultLeaseDuration)
                : new Honua.Db.Postgres.Features.Infrastructure.Coordination.NoOpDistributedLeaderElection("crs-warmup"));

        services.AddSingleton<PostgresCrsWarmupService>(serviceProvider =>
            new PostgresCrsWarmupService(
                serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                serviceProvider.GetRequiredService<ILogger<PostgresCrsWarmupService>>(),
                serviceProvider.GetRequiredService<IDistributedLeaderElection>()));

        // The warmup loop holds a connection for the leader interval. The event-handler
        // Lambdas must not: their pool is released at the end of the invocation.
        if (!Honua.Core.Features.ControlPlane.Abstractions.ControlPlaneEventHandlerHost.IsEventHandler(configuration))
        {
            services.AddHostedService(serviceProvider =>
                serviceProvider.GetRequiredService<PostgresCrsWarmupService>());
        }

        // Register import limits configuration
        services.AddSingleton(serviceProvider =>
        {
            var section = configuration.GetSection("Import:Limits");
            var limits = new Core.Features.Import.Domain.ImportLimits();

            if (section.Exists())
            {
                limits = new Core.Features.Import.Domain.ImportLimits
                {
                    BatchSize = ParsePositiveIntOrDefault(section["BatchSize"], limits.BatchSize),
                    MaxMemoryBytes = ParsePositiveLongOrDefault(section["MaxMemoryBytes"], limits.MaxMemoryBytes),
                    BackgroundJobThresholdBytes = ParsePositiveLongOrDefault(
                        section["BackgroundJobThresholdBytes"],
                        limits.BackgroundJobThresholdBytes),
                    MaxObjectStoreImportBytes = ParsePositiveLongOrDefault(
                        section["MaxObjectStoreImportBytes"],
                        limits.MaxObjectStoreImportBytes),
                    MaxPreviewSizeBytes = ParsePositiveLongOrDefault(section["MaxPreviewSizeBytes"], limits.MaxPreviewSizeBytes),
                    MaxPreviewFeatures = ParsePositiveIntOrDefault(section["MaxPreviewFeatures"], limits.MaxPreviewFeatures),
                    MaxPreviewCountScan = ParsePositiveIntOrDefault(section["MaxPreviewCountScan"], limits.MaxPreviewCountScan),
                    StreamBufferSize = ParsePositiveIntOrDefault(section["StreamBufferSize"], limits.StreamBufferSize),
                    UseTransactions = bool.TryParse(section["UseTransactions"], out var useTransactions) ? useTransactions : limits.UseTransactions,
                    ContinueOnError = bool.TryParse(section["ContinueOnError"], out var continueOnError) ? continueOnError : limits.ContinueOnError,
                    MaxFeaturesPerFile = ParseNonNegativeIntOrDefault(section["MaxFeaturesPerFile"], limits.MaxFeaturesPerFile),
                    MaxArchiveEntryBytes = ParsePositiveLongOrDefault(section["MaxArchiveEntryBytes"], limits.MaxArchiveEntryBytes),
                    MaxArchiveExtractedBytes = ParsePositiveLongOrDefault(
                        section["MaxArchiveExtractedBytes"],
                        limits.MaxArchiveExtractedBytes),
                    MaxArchiveCompressionRatio = ParsePositiveDoubleOrDefault(
                        section["MaxArchiveCompressionRatio"],
                        limits.MaxArchiveCompressionRatio),
                    MinArchiveRatioCheckedBytes = ParsePositiveLongOrDefault(
                        section["MinArchiveRatioCheckedBytes"],
                        limits.MinArchiveRatioCheckedBytes),
                    MaxArchiveEntries = ParsePositiveIntOrDefault(section["MaxArchiveEntries"], limits.MaxArchiveEntries),
                    MaxConcurrentBackgroundJobs = ParsePositiveIntOrDefault(
                        section["MaxConcurrentBackgroundJobs"],
                        limits.MaxConcurrentBackgroundJobs),
                    MaxBackgroundJobQueueDepth = ParseNonNegativeIntOrDefault(
                        section["MaxBackgroundJobQueueDepth"],
                        limits.MaxBackgroundJobQueueDepth),
                    GeometryValidityMode = Enum.TryParse<Core.Configuration.ValidationMode>(
                        section["GeometryValidityMode"],
                        ignoreCase: true,
                        out var geometryValidityMode)
                        && Enum.IsDefined(geometryValidityMode)
                            ? geometryValidityMode
                            : limits.GeometryValidityMode,
                    // The six keys below were declared on ImportLimits but never read
                    // here, so operators who tightened them saw no effect. Every settable
                    // property of the record must be assigned in this initializer; the
                    // HandParsedConfigurationSectionTests architecture guard enforces that.
                    MaxVertices = ParsePositiveIntOrDefault(section["MaxVertices"], limits.MaxVertices),
                    MaxRings = ParsePositiveIntOrDefault(section["MaxRings"], limits.MaxRings),
                    MaxWkbSize = ParsePositiveLongOrDefault(section["MaxWkbSize"], limits.MaxWkbSize),
                    MaxSingleFeatureBytes = ParsePositiveLongOrDefault(
                        section["MaxSingleFeatureBytes"],
                        limits.MaxSingleFeatureBytes),
                    ValidateGeometry = bool.TryParse(section["ValidateGeometry"], out var validateGeometry)
                        ? validateGeometry
                        : limits.ValidateGeometry,
                    SkipInvalidGeometry = bool.TryParse(section["SkipInvalidGeometry"], out var skipInvalidGeometry)
                        ? skipInvalidGeometry
                        : limits.SkipInvalidGeometry
                };
            }

            return limits;
        });

        // The datum-transformation catalog is the auditable source of truth for which PROJ
        // pipeline a (sourceSrid -> targetSrid) reprojection uses. It is also registered by
        // the GeoServices query slice; TryAdd keeps this idempotent so the import path can
        // resolve it even when GeoServices is not composed.
        services.TryAddSingleton<Honua.Core.Features.Infrastructure.Crs.IDatumTransformationCatalog>(
            static _ => Honua.Core.Features.Infrastructure.Crs.GeoServicesDatumTransformationCatalog.Create());

        // Register streaming file import service with memory-efficient batch processing
        services.AddScoped(serviceProvider =>
        {
            var limits = serviceProvider.GetRequiredService<Core.Features.Import.Domain.ImportLimits>();
            var performanceMonitor = serviceProvider.GetRequiredService<IPerformanceMonitor>();
            var logger = serviceProvider.GetRequiredService<ILogger<StreamingFileImportService>>();
            var cloudStorage = serviceProvider.GetService<Honua.Core.Features.Infrastructure.Abstractions.ICloudFileStorage>();

            return new StreamingFileImportService(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetRequiredService<ICrsDetectionService>(),
                serviceProvider.GetRequiredService<IFileFormatDetectionService>(),
                performanceMonitor,
                logger,
                limits,
                cloudStorage,
                serviceProvider.GetRequiredService<PostgresSchemaConfiguration>(),
                serviceProvider.GetService<Honua.Core.Features.Infrastructure.Crs.IDatumTransformationCatalog>(),
                serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>>())
            {
                RequirePublishedLayersAccessible = serviceProvider.GetRequiredService<ILayerPublishingService>().RequirePublishedLayersAccessibleAsync
            };
        });
        services.AddScoped<IFileImportService>(static serviceProvider =>
            Core.Features.Import.Reports.ReportingFileImportService.Decorate(
                serviceProvider,
                serviceProvider.GetRequiredService<StreamingFileImportService>()));

        // Shared catalog receipt for honua_ingest_job_artifact. Registered before MCP so the
        // process-local ledger cannot become the production store.
        services.TryAddSingleton<IServerJobArtifactImportLedger>(static serviceProvider =>
            new PostgresServerJobArtifactImportLedger(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                serviceProvider.GetRequiredService<PostgresSchemaConfiguration>(),
                serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>>()));

        // Register universal import job service using unified progress store
        // This replaces the in-memory job service with one that uses centralized progress tracking
        services.TryAddSingleton(serviceProvider =>
        {
            var scopeFactory = serviceProvider.GetRequiredService<IServiceScopeFactory>();
            var progressStore = serviceProvider.GetRequiredService<IUniversalProgressStore>();
            var performanceMonitor = serviceProvider.GetRequiredService<IPerformanceMonitor>();
            var logger = serviceProvider.GetRequiredService<ILogger<UniversalImportJobService>>();
            var leaseStore = serviceProvider.GetService<Honua.Core.Features.Infrastructure.Coordination.ILeaseStore>();
            return new UniversalImportJobService(scopeFactory, progressStore, performanceMonitor, logger,
                serviceProvider.GetService<Honua.Core.Features.Licensing.Abstractions.ILicenseOperationPolicy>(),
                serviceProvider.GetRequiredService<Core.Features.Import.Domain.ImportLimits>(),
                serviceProvider.GetService<Honua.Core.Features.Infrastructure.Abstractions.IInstanceIdentity>()?.InstanceId)
            {
                Leases = leaseStore is null ? null : new InProcessImportJobLeases(leaseStore),
            };
        });
        services.AddSingleton<IImportJobService>(static serviceProvider => serviceProvider.GetRequiredService<UniversalImportJobService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.Extensions.Hosting.IHostedService, InProcessImportJobRecoveryService>());
        services.TryAddScoped<IInterruptedImportCleanup>(static serviceProvider =>
            serviceProvider.GetRequiredService<StreamingFileImportService>());

        // Register GeoServices REST client for Geoservices service imports with resilience
        services.AddResilientHttpClient<GeoServicesRestClient>(
            "arcgis-rest",
            GeoServicesRestClient.HttpHandlerResilienceOptions,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(5);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                GeoServicesRestClient.PinnedDnsOptions))
            .AddHttpMessageHandler<MigrationRequestCountingHandler>();

        // Register the published-layer lifecycle service the importer delegates to (AutoPublish ->
        // style attach -> post-publish reconciliation). Its publishing/style/reconciliation/metadata
        // collaborators are individually optional and resolved from the container when registered, so
        // each step no-ops gracefully when its dependency is absent.
        services.AddScoped<GeoservicesLayerPublicationService>();

        // Register Geoservices import service. The optional IAttachmentStore parameter is
        // automatically resolved from the container when registered above so attachment
        // copy runs during GSR layer imports without a separate wiring step.
        services.AddScoped<IGeoservicesImportService, GeoservicesImportService>();

        // Footprint-driven batch import run catalog. Persists batch
        // composition, ordering, and per-child status backing the batch
        // orchestration endpoints. Scoped to align with the scoped orchestrator.
        services.AddScoped<IMigrationBatchRunCatalog>(serviceProvider =>
            new PostgresMigrationBatchRunCatalog(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                serviceProvider.GetRequiredService<ILogger<PostgresMigrationBatchRunCatalog>>()));

        // Migration run catalog. Persists lifecycle rows backing the
        // admin run-history write/read API.
        services.AddScoped<IMigrationRunCatalog>(serviceProvider =>
            new PostgresMigrationRunCatalog(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                serviceProvider.GetRequiredService<ILogger<PostgresMigrationRunCatalog>>()));

        // Register the post-publish reconciliation service. It probes the
        // published layer through IFeatureReader, so it is scoped to align with the scoped feature
        // store. TimeProvider is guarded here in case no host-level registration ran first.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<ReconciliationQueryBuilder>();
        services.TryAddScoped<ILayerReconciliationService, LayerReconciliationService>();

        // Register Core-level services via their own extensions
        services.AddImportSuggestionsCore();

        // Register GeoServer REST client for GeoServer migration imports with resilience
        services.TryAddTransient<MigrationRequestCountingHandler>();
        services.AddResilientHttpClient<GeoServerRestClient>(
            "geoserver-rest",
            HttpResiliencePolicies.SlowServiceDefaults,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(5);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                GeoServerRestClient.PinnedDnsOptions))
            .AddHttpMessageHandler<MigrationRequestCountingHandler>();

        // Register migration catalog writer used by apply-mode imports.
        services.AddScoped<IMigrationCatalogWriter, PostgresMigrationCatalogWriter>();
        services.AddScoped<IMigrationStyleApplicator, PostgresMigrationStyleApplicator>();

        // Register GSR migration evidence store. Replaces the Core
        // in-memory default so admin endpoints can serve persisted manifest + parity
        // artifacts across server restarts and across instances.
        // The GSR migration evidence table is resident in honua regardless of Database:Schema.
        services.RemoveAll<IGeoServicesMigrationEvidenceStore>();
        services.AddScoped<IGeoServicesMigrationEvidenceStore>(serviceProvider =>
            new PostgresGeoServicesMigrationEvidenceStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                PostgresSchemaConfiguration.DefaultMetadataSchema));

        // Register migration performance evidence store. Resolved alongside
        // the JsonTypeInfo<MigrationPerformanceEvidenceArtifact> the Server registers from
        // its source-generated context so persistence stays AOT-safe. TryAdd so a host that
        // bypasses Postgres registration retains the in-memory fallback default.
        services.TryAddScoped<IMigrationPerformanceEvidenceStore, PostgresMigrationPerformanceEvidenceStore>();

        // Register migration-run checkpoint store (ADR-0060). Overrides the Core
        // in-memory / filesystem default with the durable honua.migration_run_checkpoints
        // table so resumable migration-run state lives in the shared data plane and can
        // resume on any node. TryAdd so hosts that bypass Postgres keep the in-memory fallback.
        services.TryAddScoped<IMigrationRunCheckpointStore, PostgresMigrationRunCheckpointStore>();

        // Register GeoServer import service
        AddGeoServerImportService(services);

        // Register OGC API Features collection import with its Postgres sink.
        services.AddScoped<IOgcApiFeaturesCollectionSink>(serviceProvider =>
            new PostgresOgcApiFeaturesCollectionSink(
                serviceProvider.GetRequiredService<NpgsqlDataSource>(),
                serviceProvider.GetRequiredService<ILogger<PostgresOgcApiFeaturesCollectionSink>>(),
                serviceProvider.GetService<PostgresSchemaConfiguration>()));
        services.AddResilientHttpClient<OgcApiFeaturesImportService>(
            "ogc-api-features-import",
            HttpResiliencePolicies.SlowServiceDefaults,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(10);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                OgcApiFeaturesImportService.PinnedDnsOptions));
        services.AddScoped<IOgcApiFeaturesImportService>(serviceProvider =>
            serviceProvider.GetRequiredService<OgcApiFeaturesImportService>());

        // Register OGC service migration scanner for WFS inventory and WMS/WMTS manual-review planning.
        services.AddResilientHttpClient<OgcServiceMigrationScanner>(
            "ogc-service-migration",
            HttpResiliencePolicies.SlowServiceDefaults,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(2);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                OgcServiceMigrationScanner.PinnedDnsOptions))
            .AddHttpMessageHandler<MigrationRequestCountingHandler>();
        services.AddScoped<IOgcServiceMigrationScanner>(serviceProvider =>
            serviceProvider.GetRequiredService<OgcServiceMigrationScanner>());

        // Register OGC WFS data import service. Reuses the OGC service migration
        // scanner above for inventory + manifest planning; here we add a named HttpClient used
        // for paged GetFeature requests and the import service itself.
        services.AddResilientHttpClient(
            OgcWfsImportService.HttpClientName,
            "ogc-wfs-import",
            HttpResiliencePolicies.SlowServiceDefaults,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(5);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                OgcServiceMigrationScanner.PinnedDnsOptions));
        services.AddScoped<IOgcWfsImportService>(serviceProvider =>
        {
            var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
            var logger = serviceProvider.GetRequiredService<ILogger<OgcWfsImportService>>();
            return new OgcWfsImportService(
                serviceProvider.GetRequiredService<IOgcServiceMigrationScanner>(),
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                httpClientFactory.CreateClient(OgcWfsImportService.HttpClientName),
                logger,
                serviceProvider.GetService<PostgresSchemaConfiguration>(),
                serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PostgresSessionLockConnections>>())
            {
                // The rows are committed by then, so a cancelled request still refreshes what they are served from.
                RefreshPublishedLayers = table => ImportedSnapshotRefresher.RefreshAsync(
                    new(serviceProvider, ex => OgcWfsImportService.LogPublishedLayersNotRefreshed(logger, table.PhysicalTable, ex)),
                    table,
                    CancellationToken.None),
                RequirePublishedLayersAccessible = serviceProvider.GetRequiredService<ILayerPublishingService>().RequirePublishedLayersAccessibleAsync
            };
        });

        // First-class DAG remote source connectors (feat/etl-remote-source-connectors).
        // Each IDagFeatureSource streams features into a geoprocessing workflow by reusing
        // an existing one-shot import reader's pagination/streaming rather than bouncing
        // through a one-shot import. The geoprocessing RemoteSourceExecutor resolves these
        // at execution time through an IServiceScopeFactory scope.
        //   - source.esri-featureserver wraps the migration GeoServicesRestClient (registered above);
        //   - source.honua-layer wraps the canonical IStreamingFeatureStore query pipeline;
        //   - source.postgis mirrors the sink.external-postgis secure-connection handling;
        //   - source.ogc-features / source.wfs reuse the migration bounded-buffer GeoJSON path.
        services.AddScoped<IDagFeatureSource, GeoServicesFeatureServerDagSource>(serviceProvider =>
            new GeoServicesFeatureServerDagSource(
                serviceProvider.GetRequiredService<GeoServicesRestClient>(),
                serviceProvider.GetRequiredService<ILogger<GeoServicesFeatureServerDagSource>>()));
        services.AddScoped<IDagFeatureSource, HonuaLayerDagSource>(serviceProvider =>
            new HonuaLayerDagSource(
                serviceProvider.GetRequiredService<IStreamingFeatureStore>(),
                serviceProvider.GetService<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider>(),
                serviceProvider.GetService<ILayerSelectionFilterTranslator>())
            {
                Router = serviceProvider.GetService<FeatureProviderQueryRouter>()
            });
        services.AddScoped<IDagFeatureSource, ExternalPostgisDagSource>(_ =>
            new ExternalPostgisDagSource());

        services.AddResilientHttpClient<OgcFeaturesDagSource>(
            "dag-source-ogc-features",
            HttpResiliencePolicies.SlowServiceDefaults,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(10);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                OgcApiFeaturesImportService.PinnedDnsOptions));
        services.AddScoped<IDagFeatureSource>(serviceProvider =>
            serviceProvider.GetRequiredService<OgcFeaturesDagSource>());

        services.AddResilientHttpClient<WfsDagSource>(
            "dag-source-wfs",
            HttpResiliencePolicies.SlowServiceDefaults,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(5);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                OgcServiceMigrationScanner.PinnedDnsOptions));
        services.AddScoped<IDagFeatureSource>(serviceProvider =>
            serviceProvider.GetRequiredService<WfsDagSource>());

        // Register OGC WMTS tile-cache export service. Reuses the OGC service
        // migration scanner for inventory/manifest resolution; the dedicated HTTP client is
        // tuned for short-lived tile fetches; the sink is the Postgres-backed tile catalog.
        services.AddResilientHttpClient(
            OgcTileCacheExportService.HttpClientName,
            "ogc-tile-cache-export",
            HttpResiliencePolicies.SlowServiceDefaults,
            configureClient: client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "HonuaServer/1.0");
                client.Timeout = TimeSpan.FromMinutes(2);
            },
            configureHandler: static () => Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
                OgcServiceMigrationScanner.PinnedDnsOptions));
        services.AddScoped<IOgcTileCacheSink, PostgresOgcTileCacheSink>();

        // GSR tile/vector-tile cache package importer + serving binding.
        // The reader and import orchestrator are provider-agnostic; the serving read
        // path is Postgres-backed (reads the tile catalog populated by the importer).
        services.AddSingleton<Honua.Core.Features.TileCachePackage.Abstractions.ITileCachePackageReader,
            Honua.Core.Features.TileCachePackage.Services.GeoServicesTileCachePackageReader>();
        services.AddScoped<Honua.Core.Features.TileCachePackage.Services.TileCachePackageImportService>();
        services.AddScoped<Honua.Core.Features.TileCachePackage.Abstractions.IImportedTileCacheReader,
            Honua.Db.Postgres.Features.TileCachePackage.PostgresImportedTileCacheReader>();

        services.AddScoped<OgcTileCacheExportService>(serviceProvider =>
        {
            var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
            return new OgcTileCacheExportService(
                serviceProvider.GetRequiredService<IOgcServiceMigrationScanner>(),
                serviceProvider.GetRequiredService<IOgcTileCacheSink>(),
                httpClientFactory.CreateClient(OgcTileCacheExportService.HttpClientName),
                serviceProvider.GetRequiredService<ILogger<OgcTileCacheExportService>>());
        });

        // Register secure connection management services
        services.AddSecureConnectionServices(configuration);
        services.UseSecureConnectionProvider(configuration);

        return services;
    }

    internal static IServiceCollection AddPostgresMigrationServices(
        this IServiceCollection services,
        IConfiguration configuration,
        PostgresCoreSchemaMigrationManifest coreSchemaMigrations)
    {
        ArgumentNullException.ThrowIfNull(coreSchemaMigrations);

        // Register the read-only journal/physical-schema guard and migration runner. Both
        // canonical numbered roots flow through this runner and its public.schema_versions
        // journal; the guard rejects divergence instead of repairing it from a store path.
        AddCoreSchemaGuard(services, configuration, coreSchemaMigrations);

        // Register migration runner for schema upgrades
        services.AddSingleton<IDatabaseMigrationRunner, PostgresDatabaseMigrationRunner>();

        // Expand/contract migration-safety gate (ADR-0060 principle #3a): the runner rejects
        // pending contract-phase migrations that lack the compatibility-review marker. Enforce
        // defaults TRUE; set Database:MigrationSafety:Enforce=false to override. The same options carry
        // the journal-scoped contract-apply policy and the optional pre-migration backup hook for safe
        // single-node upgrades: ContractApplyPolicy defaults to Gate (annotated contract
        // scripts on an existing database require a one-shot HONUA_APPROVE_CONTRACT_MIGRATIONS nonce so
        // they are never applied unattended while older nodes serve), and BackupCommand is
        // configuration-source only (never writable via API/DB — RCE guard).
        services.AddOptions<Honua.Core.Configuration.MigrationSafetyOptions>()
            .Bind(configuration.GetSection(Honua.Core.Configuration.MigrationSafetyOptions.SectionName));

        // Register database compatibility checker for PostGIS preflight validation
        services.AddSingleton<IDatabaseCompatibilityChecker>(provider =>
            new PostgresDatabaseCompatibilityChecker(
                provider.GetRequiredService<ILogger<PostgresDatabaseCompatibilityChecker>>(),
                (connectionString, cancellationToken) => CreateTargetConnectionAsync(provider, connectionString, cancellationToken),
                coreSchemaMigrations.UpgradeFloor is { } upgradeFloor ? upgradeFloor.VerifyAsync : null));

        return services;
    }

    private static string ResolveManagedFeatureSchema(IServiceProvider serviceProvider, IConfiguration configuration)
        => PostgresSchemaConfiguration.ResolveFeatureStoreSchema(
            serviceProvider.GetService<ISchemaContext>()?.CurrentSchema ?? configuration["Database:Schema"]);

    private static void AddCoreSchemaGuard(
        IServiceCollection services, IConfiguration configuration, PostgresCoreSchemaMigrationManifest coreSchemaMigrations)
    {
        services.AddSingleton(coreSchemaMigrations);
        services.AddSingleton(serviceProvider =>
            new Features.Infrastructure.Migrations.PostgresCoreSchemaGuard(
                serviceProvider.GetRequiredService<PostgresCoreSchemaMigrationManifest>(),
                configuration,
                (connectionString, cancellationToken) => CreateTargetConnectionAsync(serviceProvider, connectionString, cancellationToken))
            {
                Logger = serviceProvider.GetService<Microsoft.Extensions.Logging.ILogger<Features.Infrastructure.Migrations.PostgresCoreSchemaGuard>>()
            });
        services.AddSingleton<IDatabaseSchemaGuard>(serviceProvider =>
            serviceProvider.GetRequiredService<Features.Infrastructure.Migrations.PostgresCoreSchemaGuard>());
    }

    private static async ValueTask<NpgsqlConnection> CreateTargetConnectionAsync(
        IServiceProvider provider, string connectionString, CancellationToken cancellationToken)
    {
        return await SharesServingPoolAsync(provider, connectionString, cancellationToken).ConfigureAwait(false)
            ? provider.GetRequiredService<NpgsqlDataSource>().CreateConnection()
            : new NpgsqlConnection(connectionString);
    }

    // Migrate-only composition has no serving pool. Discovery and explicit migration targets retain their
    // connection string; only the resolved serving configuration shares its managed budget.
    private static async ValueTask<bool> SharesServingPoolAsync(
        IServiceProvider provider, string connectionString, CancellationToken cancellationToken)
    {
        var cache = provider.GetService<PostgresConnectionStringCache>();
        return cache is not null && string.Equals(connectionString,
            await cache.ResolvedConnectionStringTask.WaitAsync(cancellationToken).ConfigureAwait(false),
            StringComparison.Ordinal);
    }

    // On the serving pool the server's identity is read before discovery takes its own lease, so the
    // server-owned check never waits for a second lease from the same pool.
    private static async ValueTask<NpgsqlConnection> CreateDiscoveryConnectionAsync(
        IServiceProvider provider, string connectionString, CancellationToken cancellationToken)
    {
        if (await SharesServingPoolAsync(provider, connectionString, cancellationToken).ConfigureAwait(false))
        {
            await provider.GetRequiredService<ServerFeatureTable>().CaptureAsync(cancellationToken).ConfigureAwait(false);
        }

        return await CreateTargetConnectionAsync(provider, connectionString, cancellationToken).ConfigureAwait(false);
    }

    private static void AddAttachmentUploadServices(
        IServiceCollection services, IConfiguration configuration, PostgresSchemaConfiguration schemaConfiguration)
    {
        services.AddScoped<PostgresAttachmentMaintenance>(serviceProvider =>
            new PostgresAttachmentMaintenance(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), schemaConfiguration.MetadataSchema,
                serviceProvider.GetRequiredService<PostgresAttachmentStore>()));
        if (!Honua.Core.Features.ControlPlane.Abstractions.ControlPlaneEventHandlerHost.IsEventHandler(configuration))
        {
            services.AddHostedService<PostgresAttachmentMaintenanceService>();
        }
        services.AddScoped<IAttachmentStore>(serviceProvider => serviceProvider.GetRequiredService<PostgresAttachmentStore>());
        services.AddScoped<IAttachmentNativeMetadataStore>(serviceProvider => serviceProvider.GetRequiredService<PostgresAttachmentStore>());
        services.AddScoped<IFeatureAttachmentCleanup>(serviceProvider => serviceProvider.GetRequiredService<PostgresAttachmentStore>());
        services.AddScoped<IAttachmentUploadSessionStore>(serviceProvider =>
            new PostgresAttachmentUploadSessionStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                schemaConfiguration.MetadataSchema,
                serviceProvider.GetRequiredService<PostgresAttachmentStore>()));
        services.AddScoped<IAttachmentMutationStore>(serviceProvider =>
            new PostgresAttachmentMutationStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                schemaConfiguration.MetadataSchema,
                serviceProvider.GetRequiredService<PostgresAttachmentStore>()));

    }

    private static void AddStagedUploadStores(IServiceCollection services, PostgresSchemaConfiguration schemaConfiguration)
    {
        services.AddScoped(serviceProvider => new StagedUploadDatabase(
            serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), schemaConfiguration.MetadataSchema));
        services.AddScoped<IStagedUploadSessionStore, PostgresStagedUploadSessionStore>();
        services.AddScoped<IStagedUploadCleanupStore, PostgresStagedUploadCleanupStore>();
        services.AddScoped<IStagedArtifactLeaseStore, PostgresStagedArtifactLeaseStore>();
    }

    private static int ParsePositiveIntOrDefault(string? value, int defaultValue)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : defaultValue;
    }

    private static int ParseNonNegativeIntOrDefault(string? value, int defaultValue)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : defaultValue;
    }

    private static long ParsePositiveLongOrDefault(string? value, long defaultValue)
    {
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : defaultValue;
    }

    private static double ParsePositiveDoubleOrDefault(string? value, double defaultValue)
    {
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : defaultValue;
    }

    // An unset, non-numeric or non-positive value keeps the two-second default instead of failing every save.
    private static int StyleSaveLockWaitMilliseconds(IConfiguration configuration) =>
        int.TryParse(configuration["Styles:SaveLockWaitMilliseconds"], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : 2000;

    private static void AddTableDiscoveryServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped(serviceProvider => new ServerFeatureTable(
            serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
            serviceProvider.GetService<ISchemaContext>()?.CurrentSchema ?? configuration["Database:Schema"]));
        services.AddScoped<IServerOwnedTableCheck>(serviceProvider => serviceProvider.GetRequiredService<ServerFeatureTable>());
        services.AddScoped<ITableDiscoveryService>(provider => new PostgreSqlTableDiscoveryService(
            provider.GetRequiredService<ILogger<PostgreSqlTableDiscoveryService>>(),
            new PostgreSqlTableDiscoveryOptions(
                provider.GetService<ISchemaContext>(),
                provider.GetRequiredService<PostgresSchemaConfiguration>(),
                (connectionString, cancellationToken) => CreateDiscoveryConnectionAsync(provider, connectionString, cancellationToken))
            {
                ServerFeatureTable = provider.GetRequiredService<ServerFeatureTable>()
            }));
    }

    private static void AddGeoServerImportService(IServiceCollection services)
    {
        services.AddScoped<IGeoServerImportService>(serviceProvider =>
            new GeoServerImportService(
                serviceProvider.GetRequiredService<GeoServerRestClient>(),
                serviceProvider.GetRequiredService<IDatabaseConnectionProvider>(),
                serviceProvider.GetRequiredService<ICrsRegistry>(),
                serviceProvider.GetRequiredService<ILogger<GeoServerImportService>>(),
                serviceProvider.GetService<ISldStyleConverter>(),
                serviceProvider.GetService<ILayerPublishingService>(),
                serviceProvider.GetService<IMigrationCatalogWriter>(),
                serviceProvider.GetService<IMigrationStyleApplicator>())
            {
                MigrationRunCatalog = serviceProvider.GetService<IMigrationRunCatalog>()
            });
    }

    private static void RegisterAssetStores(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<Honua.Core.Features.Assets.IAssetProfileStore, Features.Assets.PostgresAssetProfileStore>();
        services.AddScoped<Honua.Core.Features.Assets.IWorkTaskStore>(provider =>
            new Features.Assets.PostgresWorkTaskStore(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), configuration["Database:Schema"]));
        services.AddScoped<Honua.Core.Features.Assets.IWorkTaskCompletionStore>(provider =>
            new Features.Assets.PostgresWorkTaskCompletionStore(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                provider.GetRequiredService<Features.FeatureStore.PostgresFeatureStoreRefactored>(),
                configuration["Database:Schema"]));

        services.AddScoped<Honua.Core.Features.Assets.IWorkTaskAttachmentStore>(provider =>
            new Features.Assets.PostgresWorkTaskAttachmentStore(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), configuration["Database:Schema"]));
        services.AddScoped<Honua.Core.Features.Assets.IWorkTaskRequestPhotoStore>(provider =>
            new Features.Assets.PostgresWorkTaskRequestPhotoStore(
                provider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(), configuration["Database:Schema"]));
    }

    // Migrations create audit_log in the honua schema whatever Database:Schema names.
    private const string AuditLogSchema = "honua";

    private static void AddAuditLogServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<IAuditLogReader, PostgresAuditLogReader>();
        services.TryAddSingleton(new Honua.Core.Features.AuditLog.AuditChainKeySnapshot(
            configuration["AuditLog:ChainVerification:Key"],
            configuration["AuditLog:ChainVerification:PreviousKey"]));
        services.AddScoped<IAuditLogExporter, PostgresAuditLogExporter>();
        services.AddScoped<IAuditChainKeyStateProbe>(serviceProvider =>
            new PostgresAuditChainKeyStateProbe(
                serviceProvider.GetService<IAdoNetDatabaseConnectionProvider>(),
                AuditLogSchema));
        services.AddScoped<IAuditLogIntegrityVerifier>(serviceProvider =>
        {
            var keys = serviceProvider.GetRequiredService<Honua.Core.Features.AuditLog.AuditChainKeySnapshot>();
            return new PostgresAuditLogIntegrityVerifier(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                AuditLogSchema,
                new Honua.Core.Features.AuditLog.AuditChainKeySet(keys.Key, keys.RetiredKeys))
            {
                AnchorStore = serviceProvider.GetService<IAuditChainAnchorStore>(),
            };
        });
        services.AddScoped<IAuditChainGapAttestor>(serviceProvider =>
        {
            var keys = serviceProvider.GetRequiredService<Honua.Core.Features.AuditLog.AuditChainKeySnapshot>();
            return new PostgresAuditChainGapAttestor(
                new AuditChainGapAttestorDependencies(
                    serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                    serviceProvider.GetRequiredService<IAuditLog>(),
                    serviceProvider.GetRequiredService<IAuditLogIntegrityVerifier>()),
                AuditLogSchema,
                new Honua.Core.Features.AuditLog.AuditChainKeySet(keys.Key, keys.RetiredKeys));
        });
    }
}

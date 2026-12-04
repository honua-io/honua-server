// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Warehouse;
using Honua.Core.Features.Warehouse.Services;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Configuration;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Server.Features.Portal;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Startup;

internal static class InfrastructureCompositionRoot
{
    public static void RegisterInfrastructureServices(IServiceCollection services, IConfiguration configuration)
    {
        RenamedConfigurationSections.ThrowIfRetiredSectionPresent(configuration);
        DataStoreBuildPolicy.Validate(configuration);
        var warehouseProviders = new WarehouseProviderDecisions(configuration);
        warehouseProviders.MarkInfrastructureCompositionApplied();
        services.TryAddSingleton(warehouseProviders);
        var configuredProvider = configuration.GetValue<string>("DataSource:Provider");
        var provider = DataProviderNames.Normalize(configuredProvider);
        switch (provider)
        {
            case DataProviderNames.Postgis:
            case DataProviderNames.PostgreSql:
                Honua.Db.Postgres.ServiceCollectionExtensions.AddPostgreSqlServices(
                    services,
                    configuration,
                    ServerCoreSchemaMigrations.Manifest);
                // Postgres is the default server provider. Its Portal stores replace
                // process-local sharing state before the Hosting defaults are added.
                services.AddPostgresPortalSharing(configuration);
                break;
#if !HONUA_POSTGIS_ONLY
            case DataProviderNames.DuckDb:
                Honua.Db.DuckDB.ServiceCollectionExtensions.AddDuckDBServices(services, configuration);
                break;
            case DataProviderNames.MySql:
                Honua.Db.MySql.ServiceCollectionExtensions.AddMySqlServices(services, configuration);
                break;
#endif
            default:
                throw new InvalidOperationException($"Unsupported data source provider '{configuredProvider}'.");
        }

        // Wrap the provider's IFeatureWriter with the shared audit decorator
        // so destructive feature writes (deletes, bulk/transactional edits) emit
        // audit events once, at the shared edit-pipeline boundary, for every
        // protocol adapter (FeatureServer, OGC API Features, WFS-T, OData, gRPC).
        services.AddAuditingFeatureWriter();

        // Collaborative-editing lease enforcement at the same shared boundary. The
        // protocol handlers check leases too, so each surface can refuse in its own natural
        // shape; this decorator is the guarantee that a write path which does not ask —
        // WFS-T, gRPC, the OData atomic change-set, or one added later — still cannot
        // overwrite a feature another editor holds. Registered after the audit decorator so
        // a blocked edit never reaches the auditor as an applied write.
        services.AddFeatureLockEnforcingFeatureWriter();

        // Outermost: a write to a layer published over a source table is refused before any other
        // decorator sees it, because the managed writer would store it where that layer never reads.
        services.AddSourceBackedWriteGuard();

        // Registry-backed geographic-SRID classification seam. Composes the provider's
        // ICrsRegistry (registered above for providers that ship one, e.g. Postgres) with the
        // static GeographicSridClassifier fallback so DI-reachable call sites (ImageServer
        // mensuration handlers, etc.) classify arbitrary EPSG codes from live spatial_ref_sys WKT
        // rather than the static 21-code list. Scoped to match the scoped ICrsRegistry; the
        // implementation's ICrsRegistry dependency is optional, so this stays resolvable for
        // read-only providers (DuckDB/MySQL) that do not register a registry.
        services.TryAddScoped<
            Honua.Core.Features.Shared.Models.IGeographicSridClassifier,
            Honua.Core.Features.Shared.Services.RegistryGeographicSridClassifier>();

#if HONUA_INCLUDE_SQLSERVER
        // Register the SQL Server spatial provider as an additional feature backend.
        // Metadata v2 publications whose connection resolves to provider 'sqlserver'/'mssql' are routed here
        // through the shared FeatureProviderQueryRouter. Disabled when SqlServer:Enabled is explicitly false.
        if (configuration.GetValue("SqlServer:Enabled", true))
        {
            Honua.Db.SqlServer.ServiceCollectionExtensions.AddSqlServerFeatureProvider(services, configuration);
        }

#endif
#if !HONUA_POSTGIS_ONLY
        // Register the Amazon Redshift spatial provider as an additional read-only feature backend.
        // Metadata v2 publications whose connection resolves to provider 'redshift' are routed here through
        // the shared FeatureProviderQueryRouter. Disabled when Redshift:Enabled is explicitly false. Redshift
        // speaks the PostgreSQL wire protocol (Npgsql) and is AOT-friendly, so it needs no AOT carve-out.
        // Experimental gate (PA-181): Redshift requires the experimental feature flag.
        // Fail closed if the operator explicitly enables Redshift without opting into the experimental gate.
        if (warehouseProviders.Redshift.Enabled)
        {
            Honua.Db.Redshift.ServiceCollectionExtensions.AddRedshiftFeatureProvider(services, configuration);
        }

        // Metadata v2 publications whose backing connection resolves to provider 'arcgis-rest' read through a
        // live GeoServices REST FeatureServer/MapServer without copying data. Disabled when
        // GeoServicesRest:Enabled is explicitly false.
        if (configuration.GetValue("GeoServicesRest:Enabled", true))
        {
            Honua.Db.GeoServicesRest.ServiceCollectionExtensions.AddGeoServicesRestFeatureProvider(services, configuration);
        }

        // Register the Oracle spatial provider as an additional read-only feature backend.
        // Metadata v2 publications whose connection resolves to provider 'oracle'/'oracledb' are routed here
        // through the shared FeatureProviderQueryRouter. Disabled when Oracle:Enabled is explicitly false.
        // Oracle.ManagedDataAccess.Core uses internal reflection and is not Native AOT-compatible;
        // operators publishing trimmed/AOT artifacts should leave the provider disabled.
        // The AOT-verification publish (HonuaSkipOracleForAotVerification) drops the Honua.Oracle
        // ProjectReference and defines HONUA_SKIP_ORACLE, so this registration is compiled out and
        // the non-single-file-safe driver (IL3000 Assembly.Location) is never linked into the AOT image.
#if !HONUA_SKIP_ORACLE
        if (configuration.GetValue("Oracle:Enabled", true))
        {
            Honua.Db.Oracle.ServiceCollectionExtensions.AddOracleFeatureProvider(services, configuration);
        }
#endif

        // Register the Snowflake spatial provider as an additional read-only feature backend.
        // Metadata v2 publications whose connection resolves to provider 'snowflake'/'snowflakedb' are routed
        // here through the shared FeatureProviderQueryRouter. Disabled when Snowflake:Enabled is explicitly false.
        // Snowflake.Data uses internal reflection and is not Native AOT-compatible; operators publishing
        // trimmed/AOT artifacts should leave the provider disabled. The AOT-verification publish
        // (HonuaSkipSnowflakeForAotVerification) drops the Honua.Snowflake ProjectReference and defines
        // HONUA_SKIP_SNOWFLAKE, so this registration is compiled out and the non-single-file-safe driver is
        // never linked into the AOT image.
        // Experimental gate (PA-182): Snowflake requires the experimental feature flag.
        // Fail closed if the operator explicitly enables Snowflake without opting into the experimental gate.
#if !HONUA_SKIP_SNOWFLAKE
        if (warehouseProviders.Snowflake.Enabled)
        {
            Honua.Db.Snowflake.ServiceCollectionExtensions.AddSnowflakeFeatureProvider(services, configuration);
        }
#endif

        // Register the read-only Databricks read-through provider. Layers whose
        // backing connection resolves to provider 'databricks' (aliases 'databrickssql',
        // 'dbsql') are routed here. Databricks has no first-class .NET driver, so the
        // provider is a best-effort HTTP adapter over the SQL Statement Execution REST API
        // against a SQL Warehouse. It is pure-HTTP and AOT-friendly.
        // Experimental gate: Databricks requires the experimental feature flag, matching
        // Redshift (PA-181) and Snowflake (PA-182). Until this gate existed, Databricks was the
        // only one of the three warehouse providers an operator could enable without opting in —
        // configuring Databricks:Host was enough — while the identical action on Redshift threw.
        // Fail closed if the operator explicitly enables Databricks without opting into the gate.
        if (warehouseProviders.Databricks.Enabled)
        {
            Honua.Db.Databricks.ServiceCollectionExtensions.AddDatabricksFeatureProvider(services, configuration);
        }

#endif

        var duckDbEnabled = provider == DataProviderNames.DuckDb;
#if !HONUA_POSTGIS_ONLY
        if (!duckDbEnabled && configuration.GetValue("DuckDB:Enabled", false))
        {
            Honua.Db.DuckDB.ServiceCollectionExtensions.AddDuckDBManagedFeatureProvider(
                services,
                configuration,
                static () => new Honua.Core.Queries.Filters.FilterExpressionService(
                    new Honua.Core.Queries.Filters.FilterExpressionTranslator(
                        new Honua.Db.DuckDB.Queries.Filters.DuckDbSqlFilterTranslator())));
            duckDbEnabled = true;
        }
#endif

        services.TryAddScoped<IFeatureDataProviderRegistry>(serviceProvider =>
            new FeatureDataProviderRegistry(serviceProvider.GetServices<IFeatureDataProvider>()));
        services.TryAddScoped(serviceProvider =>
            new FeatureProviderQueryRouter(
                serviceProvider.GetRequiredService<Honua.Core.Features.Security.Abstractions.ISecureConnectionRegistry>(),
                serviceProvider.GetRequiredService<IFeatureDataProviderRegistry>(),
                provider));

        services.TryAddSingleton(BuildWarehouseRuntimeAvailability(warehouseProviders, duckDbEnabled));
        services.AddWarehouseAnalyticsServices();

        // Add centralized configuration management and secret services
        services.AddConfigurationManagement(configuration);

        // Audit-A1 / ADR-0044: IGeometryService's concrete NTS-backed
        // implementation lives in Server because Honua.Hosting must not
        // depend on the NetTopologySuite package graph. The hosting-side
        // validation surface (AddValidationServices) consumes the
        // IGeometryService abstraction registered here.
        services.AddSingleton<IGeometryService, GeometryService>();

        // Wrap ILayerStyleCatalog with caching decorator
        var innerStyleCatalogDescriptor = services.FirstOrDefault(d => d.ServiceType == typeof(ILayerStyleCatalog));
        if (innerStyleCatalogDescriptor != null)
        {
            services.Remove(innerStyleCatalogDescriptor);

            services.AddScoped<ILayerStyleCatalog>(sp =>
            {
                ILayerStyleCatalog innerStyleCatalog;
                if (innerStyleCatalogDescriptor.ImplementationFactory != null)
                {
                    innerStyleCatalog = (ILayerStyleCatalog)innerStyleCatalogDescriptor.ImplementationFactory(sp);
                }
                else if (innerStyleCatalogDescriptor.ImplementationType != null)
                {
                    innerStyleCatalog = (ILayerStyleCatalog)ActivatorUtilities.CreateInstance(sp, innerStyleCatalogDescriptor.ImplementationType);
                }
                else
                {
                    throw new InvalidOperationException("Unable to resolve inner ILayerStyleCatalog implementation");
                }

                var cacheOptions = sp.GetRequiredService<IOptions<CacheOptions>>().Value;
                // Catalog edits and promotions bypass layer-row writes, so their
                // current default must be read before reusing a parsed render plan.
                if (!cacheOptions.Enabled || sp.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IStyleCatalog)))
                {
                    return innerStyleCatalog;
                }

                var cacheService = sp.GetRequiredService<ICacheService>();
                var options = sp.GetRequiredService<IOptions<CacheOptions>>();
                var schemaContext = sp.GetService<ISchemaContext>();
                return new CachingLayerStyleCatalog(innerStyleCatalog, cacheService, options, schemaContext);
            });
        }

        // Wrap the provider's raster-coverage IRasterMapRenderer so a layer's bound vector
        // style is applied at pixel level on the shared render path.
        // Raster-backed renders keep the provider's native bytes; only feature layers with
        // no raster coverage fall back to the shared Skia styled-vector pipeline.
        Honua.Infrastructure.Rendering.VectorAwareRasterMapRendererServiceCollectionExtensions
            .AddVectorAwareRasterMapRendering(services);
    }

    private static WarehouseRuntimeAvailabilityState BuildWarehouseRuntimeAvailability(
        WarehouseProviderDecisions decisions,
        bool duckDbEnabled)
    {
        var states = new List<KeyValuePair<string, (bool Enabled, string? Reason)>>(decisions.All.Count + 1);
        foreach (var decision in decisions.All)
        {
            var reason = decision.Enabled
                ? null
                : decision.Supported
                    ? $"Provider '{decision.ProviderName}' is disabled by runtime configuration."
                    : $"Provider '{decision.ProviderName}' is excluded from this build profile.";
            states.Add(new KeyValuePair<string, (bool, string?)>(decision.ProviderName, (decision.Enabled, reason)));
        }

        states.Add(new KeyValuePair<string, (bool, string?)>(
            DataProviderNames.DuckDb,
            (duckDbEnabled, duckDbEnabled ? null : "DuckDB is disabled by runtime configuration or excluded from this build profile.")));
        return new WarehouseRuntimeAvailabilityState(states);
    }

    public static void ConfigureLimits(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<LimitsOptions>(options =>
        {
            configuration.GetSection(LimitsOptions.SectionName).Bind(options);

            var validator = new LimitsOptionsValidator();
            var validationResult = validator.Validate(Options.DefaultName, options);
            if (validationResult.Failed)
            {
                var failures = validationResult.Failures ?? [];
                var errorMessage = "Invalid limits configuration:" + Environment.NewLine +
                                  string.Join(Environment.NewLine, failures);
                throw new InvalidOperationException(errorMessage);
            }
        });

        services.Configure<Honua.Core.Features.Raster.Admission.RasterAdmissionOptions>(options =>
        {
            configuration.GetSection(Honua.Core.Features.Raster.Admission.RasterAdmissionOptions.SectionName).Bind(options);
            var failures = new List<string>();
            options.Validate(failures);
            if (failures.Count > 0)
            {
                throw new InvalidOperationException(
                    "Invalid raster admission configuration:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
            }
        });
        services.TryAddSingleton<Honua.Core.Features.Raster.Admission.IRasterAdmissionPolicy>(sp =>
            new Honua.Core.Features.Raster.Admission.InMemoryRasterAdmissionPolicy(
                sp.GetRequiredService<IOptionsMonitor<Honua.Core.Features.Raster.Admission.RasterAdmissionOptions>>()));

        ConfigureHeavyWorkAdmission(services, configuration);
    }

    private static void ConfigureHeavyWorkAdmission(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HeavyWorkAdmissionOptions>(options =>
        {
            configuration.GetSection(HeavyWorkAdmissionOptions.SectionName).Bind(options);
            var failures = new List<string>();
            options.Validate(failures);
            if (failures.Count > 0)
            {
                throw new InvalidOperationException(
                    "Invalid heavy-work admission configuration:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
            }
        });
        services.TryAddSingleton<Honua.Infrastructure.Rendering.IMemoryPressureProbe, Honua.Infrastructure.Rendering.GcMemoryPressureProbe>();
        services.TryAddSingleton<Honua.Infrastructure.Rendering.HeavyWorkAdmissionTelemetry>();
        services.TryAddSingleton<Honua.Infrastructure.Rendering.HeavyWorkAdmissionGate>();
    }

    public static void ConfigureTileOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<Honua.Core.Features.Tiles.TileOptions>(options =>
        {
            configuration.GetSection(Honua.Core.Features.Tiles.TileOptions.SectionName).Bind(options);
        });

        // Bind operator-defined custom tile matrix sets and expose the merged built-in +
        // custom gridset registry consumed by the OGC API Tiles and classic WMTS adapters.
        // ValidateOnStart drives the registered IValidateOptions<TileMatrixSetDefinitionOptions>
        // (TileMatrixSetOptionsValidator) so a misconfigured gridset fails the host fast.
        services.AddOptions<Honua.Core.Features.Tiles.TileMatrixSetDefinitionOptions>()
            .Bind(configuration.GetSection(Honua.Core.Features.Tiles.TileMatrixSetDefinitionOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<Honua.Core.Features.Tiles.ITileMatrixSetRegistry, Honua.Core.Features.Tiles.TileMatrixSetRegistry>();
    }

    public static void ConfigureCaching(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CacheOptions>()
            .Bind(configuration.GetSection(CacheOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<CacheOptions>, CacheOptionsValidator>();

        services.AddMemoryCache();
        services.AddDistributedMemoryCache();

        services.AddSingleton<InMemoryCacheService>();
        services.AddSingleton<ICacheService>(sp => sp.GetRequiredService<InMemoryCacheService>());
        services.AddSingleton<ICacheHealthChecker>(sp => sp.GetRequiredService<InMemoryCacheService>());

        ConfigureExternalEditRevisions(services, configuration);

        services.AddSingleton<IResponseCache>(sp =>
        {
            IResponseCache innerCache = new CacheServiceResponseCache(
                sp.GetRequiredService<ICacheService>(),
                sp.GetRequiredService<IOptions<CacheOptions>>().Value);
            if (sp.GetService<IExternalLayerRevisionSource>() is { } revisions)
            {
                innerCache = new ExternalRevisionResponseCache(innerCache, revisions);
            }

            innerCache = new ProcessCacheHitResponseCache(innerCache, sp.GetRequiredService<IHttpContextAccessor>());

            return new MonitoredResponseCacheDecorator(
                innerCache,
                sp.GetRequiredService<IPerformanceMonitor>(),
                sp.GetRequiredService<ILogger<MonitoredResponseCacheDecorator>>());
        });

        services.AddSingleton<CacheRefreshCoordinator>();
        services.AddSingleton<ICacheRefreshCoordinator>(sp => sp.GetRequiredService<CacheRefreshCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<CacheRefreshCoordinator>());

        ConfigureMetadataGraphCoherence(services);
    }

    private static void ConfigureExternalEditRevisions(IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("ExternalEdits:Enabled"))
        {
            services.TryAddSingleton<IExternalLayerRevisionSource>(sp =>
                new Honua.Server.Features.Infrastructure.Caching.PostgresExternalLayerRevisions(
                    () => sp.GetRequiredService<Honua.ControlPlane.JobStoreDatabase>(),
                    sp.GetRequiredService<IHttpContextAccessor>()));
        }
    }

    public static void ConfigureMetadataGraphCoherence(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpContextAccessor();
        services.TryAddScoped<Honua.Core.Features.Metadata.Caching.IMetadataGraphFreshnessRequirement,
            HttpMetadataGraphFreshnessRequirement>();
    }
}

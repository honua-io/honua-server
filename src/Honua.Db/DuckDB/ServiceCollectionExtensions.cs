// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.ObjectStorage;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Db.DuckDB.Features.FeatureStore;
using Honua.Db.DuckDB.Features.FeatureStore.Services;
using Honua.Db.DuckDB.Features.HealthCheck;
using DuckDB.NET.Data;
using Honua.Db.DuckDB.Features.Infrastructure;
using Honua.Db.DuckDB.Queries.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Honua.Db.DuckDB;

internal static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDuckDBServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var options = new DuckDBOptions();
        configuration.GetSection("DuckDB").Bind(options);

        DuckDBOptionsValidator.ThrowIfInvalid(options);

        // Validate and strip unsupported capabilities at startup. The DuckDB provider is
        // read-only in V1, so editing (Create/Update/Delete) and replica extract workflows
        // are removed before they reach the catalog. Extract is dropped because there is
        // no DuckDB-side replica persistence path — see ReadOnlyReplicaRepository.
        foreach (var svc in options.Services)
        {
            var originalCaps = svc.Capabilities;
            svc.Capabilities = originalCaps
                .Where(c => !c.Equals("Create", StringComparison.OrdinalIgnoreCase) &&
                            !c.Equals("Update", StringComparison.OrdinalIgnoreCase) &&
                            !c.Equals("Delete", StringComparison.OrdinalIgnoreCase) &&
                            !c.Equals("Extract", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        // Build connection string
        var connectionString = options.ReadOnly
            ? $"Data Source={options.DatabasePath};access_mode=READ_ONLY"
            : $"Data Source={options.DatabasePath}";

        services.AddSingleton<ISqlDialect>(DuckDbSqlDialect.Instance);
        // Honua.Hosting's shared FilterExpressionTranslator (wired unconditionally in
        // AddValidationServices) requires ISqlFilterTranslator regardless of provider;
        // without this every FeatureServer/OGC API Features request fails DI activation
        // outright, not just ones using a CQL2 filter.
        services.AddScoped<ISqlFilterTranslator, DuckDbSqlFilterTranslator>();

        // Register infrastructure singletons
        services.AddSingleton<DuckDBSpatialBootstrap>(sp =>
            new DuckDBSpatialBootstrap(
                options.SpatialExtensionPath,
                options.EnableH3
                    ? DuckDBExternalSourceSql.GetRequiredExtensions(options).Add("h3")
                    : DuckDBExternalSourceSql.GetRequiredExtensions(options),
                DuckDBExternalSourceSql.BuildConnectionSettingCommands(options),
                DuckDBExternalSourceSql.BuildExternalSourcePlans(options.Layers),
                sp.GetRequiredService<ILogger<DuckDBSpatialBootstrap>>(),
                DuckDBResourceLimits.FromOptions(options)));

        services.AddSingleton<DuckDBLayerRegistry>(sp =>
        {
            var mappings = BuildLayerMappings(
                options,
                connectionString,
                sp.GetRequiredService<ILogger<DuckDBLayerRegistry>>());
            return new DuckDBLayerRegistry(mappings);
        });

        // Register connection provider (scoped — new connection per request)
        services.AddScoped<IDatabaseConnectionProvider>(sp =>
            new DuckDBConnectionProvider(
                connectionString,
                sp.GetRequiredService<DuckDBSpatialBootstrap>(),
                sp.GetRequiredService<ILogger<DuckDBConnectionProvider>>()));

        // Provider-internal ADO.NET escape hatch (ADR 0046): forwards to the
        // registered provider instance.
        services.AddScoped<IAdoNetDatabaseConnectionProvider>(sp =>
            (IAdoNetDatabaseConnectionProvider)sp.GetRequiredService<IDatabaseConnectionProvider>());

        // Audit-C3 session abstraction registered alongside the legacy provider
        // during the progressive migration (see ADR 0046).
        services.AddScoped<IDatabaseSessionFactory>(sp =>
            new Features.Infrastructure.Session.DuckDbDatabaseSessionFactory(
                sp.GetRequiredService<IAdoNetDatabaseConnectionProvider>()));

        // Register query builder (scoped — depends on layer registry)
        services.AddScoped<IFeatureQueryBuilder>(sp =>
            new DuckDBFeatureQueryBuilder(
                sp.GetRequiredService<DuckDBLayerRegistry>()));

        // Register data access (scoped)
        services.AddScoped<IFeatureDataAccess>(sp =>
            new DuckDBFeatureDataAccess(
                sp.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                sp.GetRequiredService<DuckDBLayerRegistry>(),
                sp.GetService<Core.Features.Infrastructure.Monitoring.IPerformanceMonitor>(),
                sp.GetRequiredService<ILogger<DuckDBFeatureDataAccess>>()));

        // Register cache manager (scoped)
        services.AddScoped<IFeatureCacheManager>(sp =>
            new DuckDBFeatureCacheManager(
                sp.GetRequiredService<DuckDBLayerRegistry>()));

        // Register the main feature store composition, wiring optional permanent-filter
        // dependencies so row-visibility filters are enforced on DuckDB reads.
        services.AddScoped<DuckDBFeatureStore>(sp => new DuckDBFeatureStore(
            sp.GetRequiredService<IFeatureQueryBuilder>(),
            sp.GetRequiredService<IFeatureDataAccess>(),
            sp.GetRequiredService<IFeatureCacheManager>(),
            Honua.Core.Features.FeatureStore.Services.LayerReadSecurityResolver.FromServices(sp),
            sp.GetService<IMetadataV2GraphProvider>(),
            sp.GetService<IFilterExpressionService>(),
            options.EnableH3,
            sp.GetRequiredService<DuckDBManagedDataAccessFactory>(),
            sp.GetRequiredService<DuckDBLayerRegistry>()));

        AddManagedSourceServices(services, options);

        // Register segregated interfaces
        services.AddScoped<IFeatureDataProvider>(sp => sp.GetRequiredService<DuckDBFeatureStore>());
        services.AddScoped<IFeatureReader>(sp => sp.GetRequiredService<DuckDBFeatureStore>());
        services.AddScoped<IFeatureWriter>(_ => new ReadOnlyFeatureWriter("DuckDB"));
        // These no-op stores are dependency fallbacks, not feature enablement. The replica
        // conflict service is composed for every provider and must remain resolvable even when
        // the experimental sync surface is disabled.
        services.AddScoped<IReplicaRepository>(_ => new NoOpReplicaRepository());
        services.AddScoped<IReplicaConflictRepository>(_ => new NoOpReplicaConflictRepository());
        services.AddScoped<IChangeTracker>(_ => new NoOpChangeTracker());
        services.AddScoped<IVersionManager>(_ => new NoOpVersionManager());
        // Honua.Infrastructure.Services.SpatialReferenceResolver (a mandatory scoped
        // dependency of FeatureServer/ImageServer/GeometryService/gRPC) requires
        // ICrsDetectionService regardless of provider. Only Postgres ever registered one
        // (CRS detection from WKT/.prj/GeoJSON needs its spatial_ref_sys catalog), so every
        // FeatureServer query under DataSource:Provider=duckdb would fail DI activation.
        services.AddScoped<ICrsDetectionService>(_ => new NoOpCrsDetectionService());
        // SpatialReferenceResolver also requires ICrsRegistry.
        // WellKnownCrsRegistry covers CRS84/EPSG:4326/EPSG:3857 (the practical case for a
        // provider with no spatial_ref_sys-equivalent catalog) and honestly reports
        // "unsupported" for anything else.
        services.AddScoped<ICrsRegistry>(_ => new WellKnownCrsRegistry());
        // FeatureProviderQueryRouter (wired unconditionally in
        // InfrastructureCompositionRoot, regardless of primary provider) requires
        // ISecureConnectionRegistry to resolve any publication's storage-binding
        // connection. DuckDB has no honua.data_connections-equivalent catalog of its
        // own; a process-local in-memory registry keeps DI activation working and
        // supports a secondary/additional provider (e.g. SQL Server) layered on top.
        services.AddSingleton<ISecureConnectionRegistry, InMemorySecureConnectionRegistry>();
        // Honua.Protocols.OData's ODataSearchService (wired unconditionally regardless of
        // provider) requires IRelationshipStore; DuckDB documents relationship queries as
        // unsupported.
        services.AddScoped<IRelationshipStore>(_ => new ReadOnlyRelationshipStore("DuckDB"));
        // OGC API Features' shared geometry services (mandatory, wired unconditionally
        // regardless of provider) require ICoordinateTransformService.
        services.AddSingleton<ICoordinateTransformService>(_ => new WellKnownCoordinateTransformService());
        services.AddScoped<IGeoJsonFeatureStore>(sp => sp.GetRequiredService<DuckDBFeatureStore>());
        services.AddScoped<IStreamingFeatureStore>(sp => sp.GetRequiredService<DuckDBFeatureStore>());
        services.AddScoped<ITileProvider>(_ => new ReadOnlyTileProvider("DuckDB"));
        services.AddScoped<IGmlFeatureStore>(_ => new ReadOnlyGmlFeatureStore("DuckDB"));
        // The FeatureServer edit pipeline's GeometryValidator (wired unconditionally by
        // Honua.Protocols.GeoServices regardless of provider) requires
        // IGeometryTopologyValidator; only Postgres registers a real (ST_IsValid-backed)
        // one. Without this stub every applyEdits request under DataSource:Provider=duckdb
        // failed DI activation with an opaque 500 instead of the documented read-only
        // write rejection.
        services.AddScoped<IGeometryTopologyValidator>(_ => new ReadOnlyGeometryTopologyValidator("DuckDB"));

        // ReadinessCheckService requires IDatabaseHealthChecker; without this registration
        // resolving /healthz/ready under DataSource:Provider=duckdb fails DI activation
        // with InvalidOperationException. The checker drives a SELECT 1 through
        // the same scoped connection provider the feature store uses.
        services.AddScoped<IDatabaseHealthChecker, DuckDBDatabaseHealthChecker>();

        // DuckDB is read-only, so it reports SupportsTransactionalOutbox = false and the outbox
        // dispatcher does not start. Registered via TryAdd so the Postgres provider wins when
        // both backends are configured.
        services.TryAddSingleton<Honua.Core.Features.Infrastructure.Events.Outbox.IOutboxCapabilityProvider,
            Honua.Db.DuckDB.Features.Infrastructure.Events.Outbox.DuckDbOutboxCapabilityProvider>();

        return services;
    }

    public static void AddDuckDBManagedFeatureProvider(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<IFilterExpressionService> createFilterExpressionService)
    {
        var options = new DuckDBOptions();
        configuration.GetSection("DuckDB").Bind(options);
        DuckDBOptionsValidator.ThrowIfInvalid(options);
        AddManagedSourceServices(services, options);
        services.AddScoped<IFeatureDataProvider>(sp =>
        {
            var registry = new DuckDBLayerRegistry([]);
            var connection = new DuckDBConnectionProvider(
                "Data Source=:memory:",
                static (_, _) => throw new InvalidOperationException("DuckDB requires a managed object storage binding."),
                sp.GetRequiredService<ILogger<DuckDBConnectionProvider>>());
            var logger = sp.GetRequiredService<ILogger<DuckDBFeatureDataAccess>>();
            var performanceMonitor = sp.GetService<IPerformanceMonitor>();
            return new DuckDBFeatureStore(
                new DuckDBFeatureQueryBuilder(registry),
                new DuckDBFeatureDataAccess(connection, registry, performanceMonitor, logger),
                new DuckDBFeatureCacheManager(registry),
                Honua.Core.Features.FeatureStore.Services.LayerReadSecurityResolver.FromServices(sp),
                sp.GetService<IMetadataV2GraphProvider>(),
                createFilterExpressionService(),
                options.EnableH3,
                sp.GetRequiredService<DuckDBManagedDataAccessFactory>(),
                registry);
        });
    }

    private static void AddManagedSourceServices(IServiceCollection services, DuckDBOptions options)
    {
        const string managedBootstrap = "managed";
        services.AddSingleton(options);
        services.AddKeyedSingleton<DuckDBSpatialBootstrap>(managedBootstrap, (sp, _) =>
            new DuckDBSpatialBootstrap(
                options.SpatialExtensionPath,
                options.EnableH3 ? ["h3"] : [],
                [],
                [],
                sp.GetRequiredService<ILogger<DuckDBSpatialBootstrap>>(),
                DuckDBResourceLimits.ForManagedInstance(options)));
        services.AddScoped<DuckDBManagedDataAccessFactory>();
        services.AddScoped(sp => new DuckDBManagedSource(
            sp.GetRequiredKeyedService<DuckDBSpatialBootstrap>(managedBootstrap),
            sp.GetRequiredService<ILogger<DuckDBConnectionProvider>>(),
            sp.GetService<IObjectStorageConnectionResolver>(),
            sp.GetService<IImportObjectStoreReader>()));
    }

    internal static List<DuckDBLayerMapping> BuildLayerMappings(
        DuckDBOptions options, string connectionString, ILogger logger)
    {
        var mappings = new List<DuckDBLayerMapping>(options.Layers.Length);

        foreach (var layerOpt in options.Layers)
        {
            var (attributeColumns, attributeColumnTypes) = layerOpt.Attributes is { Length: > 0 }
                ? (layerOpt.Attributes.ToList(), new Dictionary<string, string>())
                : layerOpt.ExternalSource?.ObjectStorageConnectionId is not null
                    ? ([], new Dictionary<string, string>())
                    : DiscoverAttributeColumns(connectionString, options, layerOpt, logger);

            (attributeColumns, attributeColumnTypes) =
                KeepServableAttributeColumns(attributeColumns, attributeColumnTypes, layerOpt, logger);

            DuckDbLog.LayerRegistered(
                logger,
                layerOpt.Id,
                layerOpt.Table,
                layerOpt.GeometryColumn,
                layerOpt.ObjectIdColumn,
                attributeColumns.Count);

            mappings.Add(new DuckDBLayerMapping
            {
                LayerId = layerOpt.Id,
                TableName = layerOpt.Table,
                GeometryColumn = layerOpt.GeometryColumn,
                ObjectIdColumn = layerOpt.ObjectIdColumn,
                Srid = layerOpt.Srid,
                AttributeColumns = attributeColumns,
                AttributeColumnTypes = attributeColumnTypes,
                ExternalSourcePaths = layerOpt.ExternalSource is null
                    ? []
                    : [.. DuckDBExternalSourceSql.GetConfiguredPaths(layerOpt.ExternalSource)],
                ExternalSourceFormat = layerOpt.ExternalSource?.Format,
                ObjectStorageConnectionId = layerOpt.ExternalSource?.ObjectStorageConnectionId,
                ObjectStorageKey = layerOpt.ExternalSource?.ObjectStorageKey,
                BboxColumn = layerOpt.ExternalSource?.BboxColumn,
            });
        }

        return mappings;
    }

    private static (List<string> Names, Dictionary<string, string> Types) KeepServableAttributeColumns(
        List<string> names,
        Dictionary<string, string> types,
        DuckDBLayerOptions layerOpt,
        ILogger logger)
    {
        if (names.TrueForAll(DuckDBExternalSourceSql.IsSupportedAttributeName))
        {
            return (names, types);
        }

        var kept = new List<string>(names.Count);
        foreach (var name in names)
        {
            if (DuckDBExternalSourceSql.IsSupportedAttributeName(name))
            {
                kept.Add(name);
                continue;
            }

            DuckDbLog.AttributeColumnNotSupported(logger, layerOpt.Id, layerOpt.Table, name);
            types.Remove(name);
        }

        return (kept, types);
    }

    internal static (List<string> Names, Dictionary<string, string> Types) DiscoverAttributeColumns(
        string connectionString, DuckDBOptions options, DuckDBLayerOptions layerOpt, ILogger logger)
    {
        try
        {
            using var connection = new DuckDBConnection(connectionString);
            connection.Open();
            PrepareSchemaDiscoveryConnection(connection, options, layerOpt);

            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT cid, name, type FROM pragma_table_info(?)";
            var tableParam = cmd.CreateParameter();
            tableParam.Value = layerOpt.Table;
            cmd.Parameters.Add(tableParam);
            using var reader = cmd.ExecuteReader();

            var columns = new List<string>();
            var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                if (reader.IsDBNull(1))
                {
                    continue;
                }

                var columnName = reader.GetString(1);
                if (!string.Equals(columnName, layerOpt.GeometryColumn, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(columnName, layerOpt.ObjectIdColumn, StringComparison.OrdinalIgnoreCase))
                {
                    columns.Add(columnName);
                    if (!reader.IsDBNull(2))
                    {
                        types[columnName] = reader.GetString(2);
                    }
                }
            }

            return (columns, types);
        }
        // Intentionally generic: this is best-effort attribute-column discovery run
        // during startup wiring for one configured layer. Any failure (connection,
        // missing table, driver bug) is logged and degrades to an empty attribute set
        // rather than aborting startup for every other configured layer.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DuckDbLog.AttributeDiscoveryFailed(logger, layerOpt.Id, layerOpt.Table, ex);
            return ([], new Dictionary<string, string>());
        }
    }

    private static void PrepareSchemaDiscoveryConnection(
        DuckDBConnection connection,
        DuckDBOptions options,
        DuckDBLayerOptions layerOpt)
    {
        if (layerOpt.ExternalSource is null)
        {
            return;
        }

        // Discovery prepares an unlocked instance but does not lock it: a :memory:
        // instance is closed right after, and a shared file instance is locked by the
        // first request connection. On an instance a request already locked, extensions
        // and settings are in place and only this connection's temp view is missing.
        if (!DuckDBConnectionLockdown.IsLocked(connection))
        {
            PrepareDiscoveryInstance(connection, options);
        }

        ExecuteNonQuery(connection, DuckDBExternalSourceSql.BuildCreateTempViewSql(layerOpt));
    }

    private static void PrepareDiscoveryInstance(DuckDBConnection connection, DuckDBOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.SpatialExtensionPath))
        {
            ExecuteNonQuery(
                connection,
                BuildSetExtensionDirectorySql(options.SpatialExtensionPath));
        }

        foreach (var extension in DuckDBExternalSourceSql.GetRequiredExtensions(options))
        {
            var (installSql, loadSql) = ResolveExtensionBootstrapCommands(extension);
            ExecuteNonQuery(connection, installSql);
            ExecuteNonQuery(connection, loadSql);
        }

        ExecuteNonQuery(connection, "INSTALL spatial");
        ExecuteNonQuery(connection, "LOAD spatial");

        foreach (var command in DuckDBExternalSourceSql.BuildConnectionSettingCommands(options))
        {
            ExecuteNonQuery(connection, command.Sql);
        }
    }

    internal static string BuildSetExtensionDirectorySql(string extensionDirectory)
        => string.Concat("SET extension_directory=", DuckDBExternalSourceSql.QuoteLiteral(extensionDirectory));

    internal static (string InstallSql, string LoadSql) ResolveExtensionBootstrapCommands(string extension)
        => extension switch
        {
            "httpfs" => ("INSTALL httpfs", "LOAD httpfs"),
            "azure" => ("INSTALL azure", "LOAD azure"),
            _ => throw new InvalidOperationException($"Unsupported DuckDB bootstrap extension '{extension}'.")
        };

    private static void ExecuteNonQuery(DuckDBConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

}

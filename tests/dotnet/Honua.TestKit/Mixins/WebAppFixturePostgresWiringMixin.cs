// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.TestKit.Mixins;

internal static class WebAppFixturePostgresWiringMixin
{
    private const string StableTestGeocodingBaseUrl = "https://8.8.8.8/nominatim";
    private static readonly Lazy<string> _temporaryFilesDirectory =
        new(() => Directory.CreateTempSubdirectory("honua-test-temp-files-").FullName);

    // Stored files (attachments, Exports) start empty in every test process, so a run never lists
    // what an earlier run on the same host left behind.
    private static readonly Lazy<string> _fileStorageDirectory = new(CreateProcessFileStorageDirectory);

    internal static void ApplyCommonHostSettings(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Test");
        builder.UseSetting("HONUA_DEV_AUTH", "true");
        builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "true");
        builder.UseSetting("HONUA_SKIP_MIGRATIONS", "true");
    }

    internal static IDictionary<string, string?> BuildAppConfigurationDictionary(
        string connectionString,
        IDictionary<string, string?>? extraSettings = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:honua"] = connectionString,
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            // Avoid live DNS dependency during startup validation in integration tests.
            ["Geocoding:Nominatim:BaseUrl"] = StableTestGeocodingBaseUrl,
            ["Geocoding:Providers:Nominatim:BaseUrl"] = StableTestGeocodingBaseUrl,
            ["HONUA_SKIP_MIGRATIONS"] = "true",
            ["HONUA_TEST_SCHEMA_HEADERS"] = "true",
            ["Limits:Connections:RequestTimeout"] = "00:05:00",
            ["Limits:Connections:MinConnectionPoolSize"] = "0",
            ["Limits:Connections:ConnectionIdleLifetimeSeconds"] = "15",
            ["Limits:Connections:ConnectionPruningIntervalSeconds"] = "5",
            ["Limits:Query:QueryTimeout"] = "00:02:00",
            // The shipped default is the fixed /tmp/honua-temp, which another OS user on a shared
            // CI host can own; each test process keeps temporary downloads in its own directory.
            ["TemporaryFiles:StorageDirectory"] = _temporaryFilesDirectory.Value,
            ["FileStorage:Provider"] = "Local",
            ["FileStorage:LocalStorage:BasePath"] = _fileStorageDirectory.Value,
            // Request-supplied secret references are refused unless an operator permits them;
            // integration tests name variables under this prefix.
            ["Security:RequestSecretReferences:AllowedEnvironmentVariablePrefixes:0"] = "HONUA_TEST_",
            ["Security:RequestSecretReferences:DestinationBindings:0:ReferencePrefix"] = "env:HONUA_TEST_",
            ["Security:RequestSecretReferences:DestinationBindings:0:Destinations:0"] = "https://example.com",
            // The ops-health rollup sampler is a hosted background service that would
            // otherwise boot in EVERY integration-test host and add constant background
            // Postgres sampling/flush/downsample/prune load across the whole parallel
            // Server.Tests fleet — enough to time out already-contended CI shards. Default it
            // OFF in test hosts; the rollup's own tests opt back in explicitly (see
            // OpsObservabilityEndpointsTests) and the production default stays enabled.
            ["Observability:OpsHealthRollup:Enabled"] = "false",
        };

        if (extraSettings is not null)
        {
            foreach (var (key, value) in extraSettings)
            {
                settings[key] = value;
            }
        }

        return settings;
    }

    private static string CreateProcessFileStorageDirectory()
    {
        // Outside the temp directory, because a Production-environment host refuses local storage there.
        var path = Directory.CreateDirectory(
            Path.Join(AppContext.BaseDirectory, "honua-test-file-storage", Guid.NewGuid().ToString("N"))).FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteFileStorageDirectory(path);
        return path;
    }

    private static void DeleteFileStorageDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file still open at process exit leaves the directory behind in the test output folder.
        }
    }

    internal static void RemovePostgresBackedServices(IServiceCollection services)
    {
        services.RemoveAll<NpgsqlDataSource>();
        services.RemoveAll<IFeatureReader>();
        services.RemoveAll<IFeatureWriter>();
        services.RemoveAll<ITileProvider>();
        services.RemoveAll<IRelationshipStore>();
        services.RemoveAll<IStreamingFeatureStore>();
        services.RemoveAll<IAttachmentStore>();
        services.RemoveAll<IFeatureAttachmentCleanup>();
        services.RemoveAll<PostgresAttachmentStore>();
        services.RemoveAll<ITableDiscoveryService>();
        services.RemoveAll<IDatabaseHealthChecker>();
        services.RemoveAll<IDatabaseConnectionProvider>();
        // IAdoNetDatabaseConnectionProvider (ADR-0046) is a cast-factory forwarding to
        // IDatabaseConnectionProvider; remove it together so no stale descriptor survives
        // pointing at a removed dependency.
        services.RemoveAll<IAdoNetDatabaseConnectionProvider>();
        services.RemoveAll<ICrsDetectionService>();
        services.RemoveAll<IFileImportService>();
        services.RemoveAll<ISqlFilterTranslator>();
        // The composition root's no-op outbox would win over AddPostgreSqlServices' TryAdd, so a
        // PostgreSQL test host would skip the outbox row a real install writes in every edit transaction.
        services.RemoveAll<IOutboxCapabilityProvider>();
    }

    // The edited-extent pass runs outside any test's schema, so a shared host would write its graph
    // changes to the baseline partition and advance the shared cursor past other tests' edits; tests
    // drive that pass themselves inside their own schema.
    private static readonly HashSet<string> _disabledTestHostPollers = new(StringComparer.Ordinal)
    {
        "MigrationBatchBackgroundService",
        "EditedLayerExtentRefreshService",
    };

    internal static void RemoveBackgroundPollers(IServiceCollection services)
    {
        var pollers = services
            .Where(descriptor =>
                descriptor.ServiceType == typeof(IHostedService) &&
                descriptor.ImplementationType is { } implementation &&
                _disabledTestHostPollers.Contains(implementation.Name))
            .ToList();

        foreach (var descriptor in pollers)
        {
            services.Remove(descriptor);
        }
    }

    internal static IConfiguration BuildPostgresTestConfiguration(
        string connectionString,
        IDictionary<string, string?>? extraSettings = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["HONUA_TEST_SCHEMA_HEADERS"] = "true",
            ["Limits:Connections:RequestTimeout"] = "00:05:00",
            ["Limits:Connections:MinConnectionPoolSize"] = "0",
            ["Limits:Connections:ConnectionIdleLifetimeSeconds"] = "15",
            ["Limits:Connections:ConnectionPruningIntervalSeconds"] = "5",
            ["Limits:Query:QueryTimeout"] = "00:02:00",
        };

        if (extraSettings is not null)
        {
            foreach (var (key, value) in extraSettings)
            {
                settings[key] = value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
    }

    internal static void OverrideNonMultiplexingDataSource(
        IServiceCollection services,
        string connectionString,
        int maxPoolSize = 32)
    {
        services.RemoveAll<NpgsqlDataSource>();
        services.AddSingleton<NpgsqlDataSource>(_ =>
        {
            var dataSourceBuilder = new NpgsqlDataSourceBuilder(connectionString);
            dataSourceBuilder.ConnectionStringBuilder.Multiplexing = false;
            dataSourceBuilder.ConnectionStringBuilder.MinPoolSize = 0;
            dataSourceBuilder.ConnectionStringBuilder.MaxPoolSize = maxPoolSize;
            dataSourceBuilder.ConnectionStringBuilder.ConnectionIdleLifetime = 15;
            dataSourceBuilder.ConnectionStringBuilder.ConnectionPruningInterval = 5;
            // Mirror production (PostgresDataSourceFactory): keep the password in the string
            // exposed by NpgsqlDataSource.ConnectionString so IDatabaseConnectionProvider
            // .GetConnectionString() returns a value that can open a fresh connection. Without
            // this, the import snapshot-refresh / publish-materialize paths reconnect with a
            // passwordless string and fail SCRAM auth ("No password has been provided but the
            // backend requires one (in SASL/SCRAM-SHA-256)") in the FileImport integration shard.
            dataSourceBuilder.ConnectionStringBuilder.PersistSecurityInfo = true;
            return dataSourceBuilder.Build();
        });
    }

    internal static void OverrideDatabaseConnectionProvider(
        IServiceCollection services,
        Func<string?> currentSchemaAccessor)
    {
        services.RemoveAll<IDatabaseConnectionProvider>();
        services.AddScoped<IDatabaseConnectionProvider>(serviceProvider =>
        {
            var dataSource = serviceProvider.GetRequiredService<NpgsqlDataSource>();
            return new TestDatabaseConnectionProvider(dataSource, currentSchemaAccessor);
        });
    }

    internal static void ConfigureIsolatedTestServices(IServiceCollection services, IsolatedHostWiring wiring)
    {
        // The isolated host owns its fixture schema, so configure it as an operational schema
        // exactly as an operator would: a secure connection whose search path names that
        // schema then resolves under the unchanged connection policy.
        AddIsolatedPostgresServices(services, wiring, BuildFixtureOperationalSchemaSettings(wiring.CurrentSchema()));

        // Replace the Postgres-backed Metadata v2 provider with an in-memory fixture so
        // endpoints read the seeded snapshot without a migrated snapshot row being
        // present in the test database. Fall back to the fixture schema for background
        // job scopes where the HTTP test-schema header is absent, matching ISchemaContext.
        WebAppFixtureMetadataV2Mixin.RegisterDefaultMetadataV2Graph(services, wiring.CurrentSchema);
        ApplyUserConfigurations(services, wiring);
    }

    // An installed server keeps its default operational schemas and reads metadata from its database.
    internal static void ConfigureInstalledServerServices(IServiceCollection services, IsolatedHostWiring wiring)
    {
        AddIsolatedPostgresServices(services, wiring, operationalSchemaSettings: null);
        ApplyUserConfigurations(services, wiring);
    }

    private static void AddIsolatedPostgresServices(
        IServiceCollection services,
        IsolatedHostWiring wiring,
        IDictionary<string, string?>? operationalSchemaSettings)
    {
        var (connectionString, currentSchemaAccessor, _) = wiring;
        RemovePostgresBackedServices(services);
        RemoveBackgroundPollers(services);

        // Drop the composition root's schema configuration so AddPostgreSqlServices registers this one.
        services.RemoveAll<Honua.Db.Postgres.Features.Infrastructure.PostgresSchemaConfiguration>();
        Honua.Db.Postgres.ServiceCollectionExtensions.AddPostgreSqlServices(
            services,
            BuildPostgresTestConfiguration(connectionString, operationalSchemaSettings),
            Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest);

        OverrideNonMultiplexingDataSource(services, connectionString);

        // Mirror the production composition root: wrap the provider raster-coverage
        // renderer with the vector-aware styled-render decorator so
        // integration tests exercise the same IRasterMapRenderer the running server uses.
        Honua.Infrastructure.Rendering.VectorAwareRasterMapRendererServiceCollectionExtensions
            .AddVectorAwareRasterMapRendering(services);

        OverrideDatabaseConnectionProvider(services, currentSchemaAccessor);
        // Job executors open a new scope and publish into the fixture schema. The HTTP
        // test-schema header never reaches that scope, so bind ISchemaContext to the
        // same accessor the connection provider uses.
        services.RemoveAll<ISchemaContext>();
        services.AddScoped<ISchemaContext>(_ => new FixtureCurrentSchemaContext(currentSchemaAccessor));
        ShareEphemeralDataProtectionRing(services);
        StubPublicReleaseFeed(services);
    }

    private static void ApplyUserConfigurations(IServiceCollection services, IsolatedHostWiring wiring)
    {
        foreach (var configure in wiring.UserConfigurations)
        {
            configure(services);
        }
    }

    internal static IDictionary<string, string?>? BuildFixtureOperationalSchemaSettings(string? fixtureSchema)
        => string.IsNullOrWhiteSpace(fixtureSchema)
            ? null
            : new Dictionary<string, string?> { ["Database:OperationalSchemas:0"] = fixtureSchema };

    internal static void ConfigureSharedTestServices(
        IServiceCollection services,
        string connectionString,
        IDictionary<string, string?>? extraConfiguration = null)
    {
        RemovePostgresBackedServices(services);
        RemoveBackgroundPollers(services);

        var testConfiguration = BuildPostgresTestConfiguration(connectionString, extraConfiguration);
        Honua.Db.Postgres.ServiceCollectionExtensions.AddPostgreSqlServices(
            services,
            testConfiguration,
            Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest);

        OverrideNonMultiplexingDataSource(services, connectionString, maxPoolSize: 64);

        // Mirror the production composition root: wrap the provider raster-coverage
        // renderer with the vector-aware styled-render decorator so
        // integration tests exercise the same IRasterMapRenderer the running server uses.
        Honua.Infrastructure.Rendering.VectorAwareRasterMapRendererServiceCollectionExtensions
            .AddVectorAwareRasterMapRendering(services);

        // Replace the Postgres-backed Metadata v2 provider with an in-memory fixture so
        // endpoints read the seeded snapshot without a migrated snapshot row being
        // present in the test database.
        WebAppFixtureMetadataV2Mixin.RegisterDefaultMetadataV2Graph(services);
        ShareEphemeralDataProtectionRing(services);
        StubPublicReleaseFeed(services);

        // Incremental shared-host seam: request-local service overrides are
        // selected by a per-fixture opaque header. General ConfigureServices actions
        // still use ConfigureIsolatedTestServices; only the explicit opt-in API can
        // reach this registry, so unsupported registration shapes fail closed.
        services.AddSingleton<ScopedServiceOverrideRegistry>();
        services.AddSingleton<IStartupFilter, ScopedServiceOverrideStartupFilter>();
    }

    // Test hosts in one database share the configuration-document and job tables, and protected state
    // fails closed when it cannot be read. Each host's own ephemeral ring would make the rows an earlier
    // host wrote unreadable, so every ephemeral host in the process uses one ring. A host with managed
    // keys or its own provider keeps it.
    private static readonly EphemeralDataProtectionProvider SharedEphemeralRing = new();

    private static void ShareEphemeralDataProtectionRing(IServiceCollection services)
    {
        var registered = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(IDataProtectionProvider));
        if (registered?.ImplementationType == typeof(EphemeralDataProtectionProvider))
        {
            services.Replace(ServiceDescriptor.Singleton<IDataProtectionProvider>(SharedEphemeralRing));
        }
    }

    // CI runners share an egress IP and hit GitHub's unauthenticated rate limit (HTTP 403)
    // when every test host polls the public release feed on startup. Answer 404 for that
    // single endpoint so tests do not depend on external reachability or quota.
    private static void StubPublicReleaseFeed(IServiceCollection services)
        => services.AddHttpClient(OpsSelfCheckSource.HttpClientName)
            .AddHttpMessageHandler(static () => new MissingReleaseFeedHandler());

    private sealed class MissingReleaseFeedHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (string.Equals(
                    request.RequestUri?.AbsoluteUri,
                    OpsSelfCheckSource.ReleasesEndpoint,
                    StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    RequestMessage = request,
                });
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}

internal sealed record IsolatedHostWiring(
    string ConnectionString,
    Func<string?> CurrentSchema,
    IEnumerable<Action<IServiceCollection>> UserConfigurations);

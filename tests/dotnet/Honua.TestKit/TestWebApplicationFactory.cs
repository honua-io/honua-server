// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text;
using System.Collections.Concurrent;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.HealthCheck.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Security;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Server.Features.Operations;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Honua.TestKit;

public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    private const string StableTestGeocodingBaseUrl = "https://8.8.8.8/nominatim";
    private readonly string _environmentName;
    private readonly Action<IWebHostBuilder>? _configure;
    private readonly IReadOnlyDictionary<string, string?>? _bootstrapSettings;

    public TestWebApplicationFactory()
        : this("Test")
    {
    }

    private TestWebApplicationFactory(string environmentName, IReadOnlyDictionary<string, string?>? bootstrapSettings = null,
        Action<IWebHostBuilder>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);
        _environmentName = environmentName;
        _bootstrapSettings = bootstrapSettings;
        _configure = configure;
    }

    public static TestWebApplicationFactory CreateForEnvironment(string environmentName, Action<IWebHostBuilder>? configure = null)
        => new(environmentName, configure: configure);

    internal static TestWebApplicationFactory CreateWithInProcessTestKeyCustody(string connectionString,
        Action<IWebHostBuilder>? configure = null, string environmentName = "Production")
        => new(environmentName, new Dictionary<string, string?>(ManagedKeyCustodyFixtureExtensions.BootstrapSettings)
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["ConnectionStrings:honua"] = connectionString,
            ["HONUA_SKIP_MIGRATIONS"] = "true",
        }, configure);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ConfigureForTests(builder, _environmentName);
        if (_bootstrapSettings is not null)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(_bootstrapSettings));
            builder.ConfigureTestServices(ManagedKeyCustodyFixtureExtensions.ConfigureServices);
        }

        _configure?.Invoke(builder);
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        if (_bootstrapSettings is not null)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(_bootstrapSettings));
        }

        return ConfiguredWebApplicationFactory.StartInEnvironment(
            () => base.CreateHost(builder),
            _environmentName,
            enableTestSchemaHeaders: string.Equals(_environmentName, "Test", StringComparison.OrdinalIgnoreCase));
    }

    internal static void ConfigureForTests(IWebHostBuilder builder)
        => ConfigureForTests(builder, "Test");

    internal static void ConfigureForTests(IWebHostBuilder builder, string environmentName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);
        builder.UseEnvironment(environmentName);
        TestHostHttpClientLifetime.Apply(builder);
        builder.ConfigureServices((context, services) =>
        {
            services.AddScoped<IDatabaseHealthChecker, Honua.TestKit.Infrastructure.MockHealthyDatabaseChecker>();
            services.AddScoped<TestFeatureStore>();
            services.AddScoped<IFeatureReader>(provider => provider.GetRequiredService<TestFeatureStore>());
            services.AddScoped<IFeatureWriter>(provider => provider.GetRequiredService<TestFeatureStore>());
            services.AddScoped<ITileProvider>(provider => provider.GetRequiredService<TestFeatureStore>());
            services.AddScoped<IRelationshipStore>(provider => provider.GetRequiredService<TestFeatureStore>());
            services.AddScoped<IStreamingFeatureStore>(provider => provider.GetRequiredService<TestFeatureStore>());
            services.RemoveAll<IChangeTracker>();
            services.RemoveAll<IReplicaStore>();
            services.RemoveAll<IReplicaRepository>();
            // This factory uses test-owned providers and HONUA_SKIP_MIGRATIONS; its fixture
            // tables are intentionally not represented in the production DbUp journal.
            services.RemoveAll<IDatabaseSchemaGuard>();
            services.RemoveAll<Honua.Db.Postgres.Features.Infrastructure.Migrations.PostgresCoreSchemaGuard>();
            services.AddSingleton<IDatabaseSchemaGuard>(FixtureBypassDatabaseSchemaGuard.Instance);
            services.AddSingleton<IChangeTracker, InMemoryChangeTracker>();
            services.AddSingleton<IReplicaStore, InMemoryReplicaStore>();
            // The default host registers the Postgres-backed IReplicaRepository (which needs a real
            // IAdoNetDatabaseConnectionProvider). This fixture has no real database, so substitute a
            // persistence-capable in-memory repository. Without it, the replica write endpoints'
            // RequireReplicaPersistenceSupport check fails to resolve IReplicaRepository and
            // surfaces a 500 instead of exercising RBAC/sync behavior.
            services.AddSingleton<IReplicaRepository, InMemoryReplicaRepository>();
            services.AddScoped<ISecureConnectionRegistry, NullSecureConnectionRegistry>();
            services.AddScoped<IConnectionEncryptionService, NullConnectionEncryptionService>();
            services.AddScoped<ISecureConnectionResolver, NullSecureConnectionResolver>();
            services.AddScoped<ILayerPublishingService, NullLayerPublishingService>();
            services.AddSingleton<IDatabaseMigrationRunner, NullDatabaseMigrationRunner>();
            services.AddSingleton<IDatabaseConnectionStringBuilder, TestDatabaseConnectionStringBuilder>();
            services.AddSingleton<ILeaderElectionStrategy, NoOpLeaderElectionStrategy>();
            services.AddScoped<IAlertAdminStore, NullAlertAdminStore>();
            services.RemoveAll<IAuditLog>();
            // Non-Test hosts may run OperationRuntimeStartupValidator, which refuses a
            // non-persisted sink. Test hosts keep the null sink.
            if (context.HostingEnvironment.IsEnvironment("Test"))
            {
                services.AddSingleton<IAuditLog>(NullAuditLog.Instance);
            }
            else
            {
                services.AddSingleton<IAuditLog, PersistedTestAuditLog>();
            }
            UseInMemoryAuthenticationState(services);
            UseInMemoryFeatureEvents(services);
            // The connection string names no live database, so feature leases stay in process as well.
            services.RemoveAll<IFeatureLockService>();
            services.AddSingleton<IFeatureLockService>(provider => new InMemoryFeatureLockService(provider.GetService<TimeProvider>()));
            RemoveDurableOperationHostedServices(services);
            services.AddScoped<ISqlFilterTranslator, AllowAllSqlFilterTranslator>();
        });
        builder.ConfigureAppConfiguration((context, configBuilder) =>
        {
            // Outside the temp directory, because a Production-environment host refuses local storage there.
            var attachmentsPath = Path.Join(AppContext.BaseDirectory, "honua-test-storage");
            configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Alerts:Enabled"] = "false",
                ["ConnectionStrings:DefaultConnection"] = TestConnectionStrings.DefaultPostgresConnectionString,
                ["ConnectionStrings:honua"] = TestConnectionStrings.DefaultPostgresConnectionString,
                // Avoid live DNS dependency during startup validation in tests.
                ["Geocoding:Nominatim:BaseUrl"] = StableTestGeocodingBaseUrl,
                ["Geocoding:Providers:Nominatim:BaseUrl"] = StableTestGeocodingBaseUrl,
                ["HONUA_SKIP_MIGRATIONS"] = "true",
                ["Database:StartupResilience:DatabaseStartingWait"] = "00:00:00",
                ["HONUA_SERVE_API_DOCS"] = "true",
                // Non-Test environments (e.g. Development/Production startup tests) run the production
                // Postgres data source factory whose default MinConnectionPoolSize=20 would pre-warm
                // 20 physical connections per test host against a shared CI Postgres container.
                ["Limits:Connections:MinConnectionPoolSize"] = "0",
                ["Limits:Connections:ConnectionIdleLifetimeSeconds"] = "15",
                ["Limits:Connections:ConnectionPruningIntervalSeconds"] = "5",
                ["FileStorage:Provider"] = "Local",
                ["FileStorage:LocalStorage:BasePath"] = attachmentsPath,
                ["FileStorage:LocalStorage:CreateDirectoryIfNotExists"] = "true"
            });
        });
    }

    private static void UseInMemoryFeatureEvents(IServiceCollection services)
    {
        services.RemoveAll<IFeatureChangeEventStore>();
        services.RemoveAll<IFeatureChangeEventStoreHealth>();
        services.RemoveAll<IFeatureChangeEventPublisher>();
        services.AddSingleton<FakeFeatureChangeEventStore>();
        services.AddSingleton<IFeatureChangeEventStore>(provider => provider.GetRequiredService<FakeFeatureChangeEventStore>());
        services.AddSingleton<IFeatureChangeEventStoreHealth>(provider => provider.GetRequiredService<FakeFeatureChangeEventStore>());
        services.AddSingleton<IFeatureChangeEventPublisher>(provider => provider.GetRequiredService<FakeFeatureChangeEventStore>());
    }

    // Authentication state belongs to this database-free host, including when
    // a test selects Production to exercise its authentication policy.
    private static void UseInMemoryAuthenticationState(IServiceCollection services)
    {
        services.RemoveAll<IAdminApiKeyStore>();
        services.AddSingleton<IAdminApiKeyStore, InMemoryAdminApiKeyStore>();
        services.RemoveAll<ITokenReplayStore>();
        services.AddSingleton<ITokenReplayStore, InMemoryTokenReplayStore>();
        services.RemoveAll<ISecurityTokenStore>();
        services.AddSingleton<ISecurityTokenStore, InMemorySecurityTokenStore>();
    }

    // Durable operation startup checks and reconcilers require real persistence.
    private static void RemoveDurableOperationHostedServices(IServiceCollection services)
    {
        Type[] durableOperationServices =
            [typeof(OperationRuntimeStartupValidator), typeof(PlannedProposalReconciler), typeof(QueuedOperationReconciler)];
        foreach (var descriptor in services.Where(descriptor =>
                     descriptor.ServiceType == typeof(IHostedService) &&
                     durableOperationServices.Contains(descriptor.ImplementationType)).ToArray())
        {
            services.Remove(descriptor);
        }
    }

    private sealed class NullSecureConnectionRegistry : ISecureConnectionRegistry
    {
        public Task<DataConnection> CreateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
            => Task.FromResult(connection);

        public Task RegisterConnectionAsync(DataConnection connection)
            => Task.CompletedTask;

        public Task<DataConnection?> GetConnectionAsync(string connectionId)
            => Task.FromResult<DataConnection?>(null);

        public Task<DataConnection?> GetConnectionAsync(string connectionId, CancellationToken cancellationToken)
            => Task.FromResult<DataConnection?>(null);

        public Task<DataConnection?> GetConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult<DataConnection?>(null);

        public Task<DataConnection?> GetConnectionByNameAsync(string name, CancellationToken cancellationToken = default)
            => Task.FromResult<DataConnection?>(null);

        public Task<IEnumerable<DataConnection>> GetAllConnectionsAsync()
            => Task.FromResult<IEnumerable<DataConnection>>(Array.Empty<DataConnection>());

        public Task<IEnumerable<DataConnection>> GetActiveConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<DataConnection>>(Array.Empty<DataConnection>());

        public Task<DataConnection> UpdateConnectionAsync(DataConnection connection, CancellationToken cancellationToken = default)
            => Task.FromResult(connection);

        public Task<bool> RemoveConnectionAsync(string connectionId)
            => Task.FromResult(false);

        public Task<bool> DeleteConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<Dictionary<string, ConnectionHealthStatus>> TestAllConnectionsAsync()
            => Task.FromResult(new Dictionary<string, ConnectionHealthStatus>());

        public Task UpdateHealthStatusAsync(string connectionId, bool isHealthy, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NullConnectionEncryptionService : IConnectionEncryptionService
    {
        public Task<byte[]> EncryptConnectionStringAsync(Guid connectionId, string connectionString)
            => Task.FromResult(Encoding.UTF8.GetBytes(connectionString ?? string.Empty));

        public Task<string> DecryptConnectionStringAsync(Guid connectionId, byte[] encryptedData, int keyVersion)
            => Task.FromResult(Encoding.UTF8.GetString(encryptedData ?? Array.Empty<byte>()));

        public Task<int> GetCurrentKeyVersionAsync() => Task.FromResult(1);

        public Task<int> RotateKeyAsync() => throw new NotSupportedException(
            "In-place key rotation is not supported.");

        public Task<bool> ValidateEncryptionAsync() => Task.FromResult(true);
    }

    private sealed class NullSecureConnectionResolver : ISecureConnectionResolver
    {
        public Task<string> ResolveConnectionStringAsync(string connectionName, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Empty);

        public Task<string> ResolveConnectionStringAsync(Guid connectionId, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Empty);

        public Task<bool> TestConnectionHealthAsync(string connectionName, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<string>> GetAvailableConnectionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }

    private sealed class TestDatabaseConnectionStringBuilder : IDatabaseConnectionStringBuilder
    {
        public string BuildConnectionString(
            string host,
            int port,
            string databaseName,
            string username,
            string password,
            SslMode sslMode)
        {
            return $"Host={host};Port={port};Database={databaseName};Username={username};Password={password};SslMode={sslMode}";
        }

        public Task<string> BuildConnectionStringAsync(DataConnection connection)
        {
            var connectionString = BuildConnectionString(
                connection.Host,
                connection.Port,
                connection.DatabaseName,
                connection.Username,
                password: string.Empty,
                connection.SslMode);
            return Task.FromResult(connectionString);
        }

        public bool ValidateConnectionString(string connectionString)
            => !string.IsNullOrWhiteSpace(connectionString);
    }

    private sealed class PersistedTestAuditLog : IAuditLog
    {
        public bool IsPersisted => true;

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(auditEvent);
            return Task.FromResult<string?>(Guid.NewGuid().ToString("N"));
        }
    }

    private sealed class NoOpLeaderElectionStrategy : ILeaderElectionStrategy
    {
        public bool IsLeader => false;

        public bool LastAcquireFaulted => false;

        public string InstanceId => "test";

        public Task<bool> TryAcquireAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task ReleaseAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NullAlertAdminStore : IAlertAdminStore
    {
        public Task<IReadOnlyList<AlertZoneDefinition>> ListZonesAsync(string? serviceId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AlertZoneDefinition>>(Array.Empty<AlertZoneDefinition>());

        public Task<AlertZoneDefinition?> GetZoneAsync(long zoneId, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertZoneDefinition?>(null);

        public Task<AlertZoneDefinition> CreateZoneAsync(AlertZoneDefinition zone, CancellationToken cancellationToken = default)
            => Task.FromException<AlertZoneDefinition>(new NotSupportedException("Alerts are not available in this test fixture."));

        public Task<AlertZoneDefinition?> UpdateZoneAsync(AlertZoneDefinition zone, CancellationToken cancellationToken = default)
            => Task.FromException<AlertZoneDefinition?>(new NotSupportedException("Alerts are not available in this test fixture."));

        public Task<bool> DeleteZoneAsync(long zoneId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<AlertRuleDefinition>> ListRulesAsync(string? serviceId, int? layerId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AlertRuleDefinition>>(Array.Empty<AlertRuleDefinition>());

        public Task<AlertRuleDefinition?> GetRuleAsync(long ruleId, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertRuleDefinition?>(null);

        public Task<AlertRuleDefinition> CreateRuleAsync(AlertRuleDefinition rule, CancellationToken cancellationToken = default)
            => Task.FromException<AlertRuleDefinition>(new NotSupportedException("Alerts are not available in this test fixture."));

        public Task<AlertRuleDefinition?> UpdateRuleAsync(AlertRuleDefinition rule, CancellationToken cancellationToken = default)
            => Task.FromException<AlertRuleDefinition?>(new NotSupportedException("Alerts are not available in this test fixture."));

        public Task<bool> DeleteRuleAsync(long ruleId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<AlertRuleHealthSnapshot?> GetRuleHealthAsync(long ruleId, int recentTriggerLimit, CancellationToken cancellationToken = default)
            => Task.FromResult<AlertRuleHealthSnapshot?>(null);
    }

    private sealed class InMemoryChangeTracker : IChangeTracker
    {
        public Task<long> GetCurrentGenerationAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(1L);

        public Task<IReadOnlyList<FeatureChange>> GetChangesSinceAsync(
            long sinceGeneration,
            int[] layerIds,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FeatureChange>>(Array.Empty<FeatureChange>());
    }

    private sealed class InMemoryReplicaStore : IReplicaStore
    {
        private readonly ConcurrentDictionary<string, ReplicaState> _replicas = new(StringComparer.OrdinalIgnoreCase);

        public Task SetAsync(ReplicaState replica, CancellationToken cancellationToken = default)
        {
            _replicas[replica.ReplicaId] = replica;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetSyncStateAsync(
            ReplicaState replica,
            long expectedLastSyncGeneration,
            long expectedUploadBaseGeneration,
            CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (!_replicas.TryGetValue(replica.ReplicaId, out var current) ||
                    current.LastSyncGeneration != expectedLastSyncGeneration ||
                    current.UploadBaseGeneration != expectedUploadBaseGeneration)
                {
                    return Task.FromResult(false);
                }

                if (_replicas.TryUpdate(replica.ReplicaId, replica, current))
                {
                    return Task.FromResult(true);
                }
            }
        }

        public Task<bool> TrySetResyncTargetAsync(
            string replicaId,
            ResyncTargetUpdate update,
            CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (!_replicas.TryGetValue(replicaId, out var current) ||
                    current.ResyncTargetGeneration != update.Expected ||
                    (update.Next is { } next && current.LastSyncGeneration >= next))
                {
                    return Task.FromResult(false);
                }

                if (_replicas.TryUpdate(replicaId, current with { ResyncTargetGeneration = update.Next }, current))
                {
                    return Task.FromResult(true);
                }
            }
        }

        public Task<ReplicaState?> GetAsync(string replicaId, CancellationToken cancellationToken = default)
        {
            _replicas.TryGetValue(replicaId, out var replica);
            return Task.FromResult(replica);
        }

        public Task<IReadOnlyList<ReplicaState>> ListByServiceAsync(string serviceId, CancellationToken cancellationToken = default)
        {
            var matches = _replicas.Values
                .Where(replica => string.Equals(replica.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(replica => replica.CreatedAt)
                .ThenBy(replica => replica.ReplicaId, StringComparer.Ordinal)
                .ToArray();
            return Task.FromResult<IReadOnlyList<ReplicaState>>(matches);
        }

        public Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default)
            => Task.FromResult(_replicas.TryRemove(replicaId, out _));
    }

    private sealed class InMemoryReplicaRepository : IReplicaRepository
    {
        private readonly ConcurrentDictionary<string, ReplicaRecord> _records = new(StringComparer.OrdinalIgnoreCase);

        public bool SupportsReplicaPersistence => true;

        public Task UpsertAsync(ReplicaRecord record, CancellationToken cancellationToken = default)
        {
            _records[record.ReplicaId] = record;
            return Task.CompletedTask;
        }

        public Task<bool> TryUpdateSyncStateAsync(
            ReplicaRecord record,
            long expectedLastSyncGeneration,
            long expectedUploadBaseGeneration,
            CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (!_records.TryGetValue(record.ReplicaId, out var current) ||
                    current.LastSyncGeneration != expectedLastSyncGeneration ||
                    current.UploadBaseGeneration != expectedUploadBaseGeneration)
                {
                    return Task.FromResult(false);
                }

                if (_records.TryUpdate(record.ReplicaId, record, current))
                {
                    return Task.FromResult(true);
                }
            }
        }

        public Task<bool> TryUpdateResyncTargetAsync(
            string replicaId,
            ResyncTargetUpdate update,
            CancellationToken cancellationToken = default)
        {
            while (true)
            {
                if (!_records.TryGetValue(replicaId, out var current) ||
                    current.ResyncTargetGeneration != update.Expected ||
                    (update.Next is { } next && current.LastSyncGeneration >= next))
                {
                    return Task.FromResult(false);
                }

                if (_records.TryUpdate(replicaId, current with { ResyncTargetGeneration = update.Next }, current))
                {
                    return Task.FromResult(true);
                }
            }
        }

        public Task<ReplicaRecord?> GetAsync(string replicaId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_records.TryGetValue(replicaId, out var record) ? record : (ReplicaRecord?)null);
        }

        public Task<IReadOnlyList<ReplicaRecord>> ListByServiceAsync(string serviceId, CancellationToken cancellationToken = default)
        {
            var matches = _records.Values
                .Where(record => string.Equals(record.ServiceId, serviceId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Task.FromResult<IReadOnlyList<ReplicaRecord>>(matches);
        }

        public Task<bool> RemoveAsync(string replicaId, CancellationToken cancellationToken = default)
            => Task.FromResult(_records.TryRemove(replicaId, out _));
    }

    private sealed class AllowAllSqlFilterTranslator : ISqlFilterTranslator
    {
        public SqlFragment Translate(FilterExpression filter, Core.Features.Metadata.Domain.V2.MetadataV2Object resource)
            => new("1=1", Array.Empty<object?>());
    }

    private sealed class NullLayerPublishingService : ILayerPublishingService
    {
        public Task<IReadOnlyList<PublishedLayerSummary>> ListPublishedLayersAsync(
            string connectionString,
            string serviceName,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<PublishedLayerSummary>>(Array.Empty<PublishedLayerSummary>());
        }

        public Task<PublishedLayerPage> ListPublishedLayersPageAsync(
            string connectionString,
            PublishedLayerPageQuery query,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new PublishedLayerPage
            {
                Items = [],
                Page = query.Page,
                PageSize = query.PageSize,
                Total = 0,
            });

        public Task<PublishedLayerSummary> PublishLayerAsync(
            string connectionString,
            LayerPublishRequest request,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Layer publishing is not available in this test fixture.");
        }

        public Task<PublishedLayerSummary?> LinkExistingLayerToServiceAsync(
            string connectionString,
            int layerId,
            string serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<PublishedLayerSummary?>(null);
        }

        public Task<TablePublishValidationResult> ValidateTableForPublishAsync(
            string connectionString,
            TablePublishValidationRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new TablePublishValidationResult
            {
                IsValid = false,
                Status = "invalid",
                Schema = request.Schema,
                Table = request.Table,
                ServiceName = request.ServiceName ?? "default",
                Checks =
                [
                    new TablePublishValidationCheck
                    {
                        Code = "not-supported",
                        Severity = "error",
                        Message = "Layer publishing validation is not available in this test fixture."
                    }
                ]
            });
        }

        public Task<PublishedLayerSummary?> SetLayerEnabledAsync(
            string connectionString,
            int layerId,
            string? serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<PublishedLayerSummary?>(null);
        }

        public Task<IReadOnlyList<PublishedLayerSummary>> SetServiceLayersEnabledAsync(
            string connectionString,
            string serviceName,
            bool enabled,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<PublishedLayerSummary>>(Array.Empty<PublishedLayerSummary>());
        }

        public Task<LayerExtentRefreshResult?> RefreshLayerExtentsAsync(
            string connectionString,
            string serviceName,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<LayerExtentRefreshResult?>(null);
        }

        public Task<MaterializedFeatureRefreshResult?> RefreshMaterializedFeaturesAsync(
            string connectionString,
            int layerId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<MaterializedFeatureRefreshResult?>(null);
        }

        public Task<IReadOnlyList<MaterializedFeatureRefreshResult>> RefreshMaterializedFeaturesForSourceTableAsync(
            string connectionString,
            string? schema,
            string table,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<MaterializedFeatureRefreshResult>>([]);
        }
    }

    private sealed class NullDatabaseMigrationRunner : IDatabaseMigrationRunner
    {
        public Task<DatabaseMigrationPlan> PlanMigrationsAsync(
            string connectionString,
            Assembly migrationsAssembly,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(DatabaseMigrationPlan.Succeeded());
        }

        public Task<DatabaseMigrationResult> RunMigrationsAsync(
            string connectionString,
            Assembly migrationsAssembly,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(DatabaseMigrationResult.Succeeded());
        }
    }
}

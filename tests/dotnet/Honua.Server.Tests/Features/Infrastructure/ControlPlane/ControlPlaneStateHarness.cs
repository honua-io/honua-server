// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Server.Features.Admin.TileOperations;
using Honua.Server.Features.Infrastructure.Coordination;
using Honua.Server.Features.Infrastructure.Progress;
using Honua.Server.Features.Operations;
using Honua.Server.Features.Infrastructure.SecurityState;
using Honua.Server.Features.Infrastructure.McpSessions;
using Honua.Server.Features.Protocols.Wfs20;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.RegularExpressions;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

// The control-plane state tables beside the job substrate, in a schema of their own. Each store
// factory returns a new instance over the same tables, which is what a second node is.
internal sealed partial class ControlPlaneStateHarness : IAsyncDisposable
{
    // The base catalog migration names the feature table without a schema; the harness owns one.
    [GeneratedRegex(@"(?<![\w.""])features\b")]
    private static partial Regex UnqualifiedFeaturesTable();

    private static readonly string[] _migrationResourceNames =
    [
        "Honua.Server.Migrations.031_CreateMetadataV2Snapshot.sql",
        "Honua.Server.Migrations.148_CreateControlPlaneState.sql",
        "Honua.Server.Migrations.149_CreateSecurityState.sql",
        "Honua.Server.Migrations.150_CreateOAuthClientsAndOperationProgress.sql",
        "Honua.Server.Migrations.153_CreateVersionJobsAndTileGenerationCheckpoints.sql",
        "Honua.Server.Migrations.154_CreatePackageDraftsAndMcpSessions.sql",
        "Honua.Server.Migrations.156_CreateConfigurationDocuments.sql",
        "Honua.Server.Migrations.161_CreateOpsNotificationSchedules.sql",
        "Honua.Server.Migrations.250_AddOpsFindingAcknowledgement.sql",
        "Honua.Server.Migrations.174_CreateOperationProposalBatches.sql",
        "Honua.Server.Migrations.192_CreateWfsStoredQueries.sql",
        "Honua.Server.Migrations.201_CreateEmbedKeyUsage.sql",
        "Honua.Server.Migrations.212_CreateConfigurationDocumentRevisions.sql",
        "Honua.Server.Migrations.267_PreserveConfigurationDocumentRevisions.sql",
        "Honua.Server.Migrations.306_KeepConfigurationDocumentRevisionWithoutPayloadChange.sql",
        "Honua.Server.Migrations.221_CreateProposalEvidenceConsumptions.sql",
        "Honua.Server.Migrations.230_CreateAuthenticationFailureWindows.sql",
        "Honua.Server.Migrations.245_CreateEmbedAnalyticsEvents.sql",
        "Honua.Server.Migrations.272_CreateRateLimitCounters.sql",
        "Honua.Server.Migrations.309_CreateMcpProvenanceReceipts.sql"
    ];

    // These tables stay in the honua schema in production; the test installs them in its own schema.
    private static readonly string[] _sceneAndPolicyMigrationResourceNames =
    [
        "Honua.Server.Migrations.023_CreateSceneDatasetRegistry.sql",
        "Honua.Server.Migrations.065_CreateRlsPolicies.sql",
        "Honua.Server.Migrations.068_CreateFieldMaskPolicies.sql",
        "Honua.Server.Migrations.216_AdvanceConfigurationGenerationOnSceneAndPolicyChanges.sql"
    ];

    private static readonly string[] _layerAndServiceMigrationResourceNames =
    [
        "Honua.Server.Migrations.001_CreateHonuaSchema.sql",
        "Honua.Server.Migrations.244_AdvanceConfigurationGenerationOnLayerAndServiceChanges.sql"
    ];

    private readonly IDatabaseFixture _fixture;
    private readonly ControlPlaneSchemaPool _pool;
    private readonly PostgresJobSubstrateHarness _jobs;
    private int _disposed;

    private ControlPlaneStateHarness(IDatabaseFixture fixture, ControlPlaneSchemaPool pool, PostgresJobSubstrateHarness jobs)
    {
        _fixture = fixture;
        _pool = pool;
        _jobs = jobs;
        Leases = new PostgresLeaseStore(jobs.JobStore);
    }

    private readonly IDataProtectionProvider _sharedKeyRing = new EphemeralDataProtectionProvider();

    public ILeaseStore Leases { get; }

    public ControlPlaneRetentionOptions Retention { get; } = new();

    public NpgsqlDataSource DataSource => _jobs.DataSource;

    public PostgresExecutionJobStore CreateJobStore() => _jobs.CreateNodeJobStore();

    public static Task<ControlPlaneStateHarness> CreateAsync(IDatabaseFixture fixture, string testClassName)
        => CreateAsync(fixture, testClassName, ControlPlaneSchemaPool.Shared);

    public static async Task<ControlPlaneStateHarness> CreateAsync(
        IDatabaseFixture fixture,
        string testClassName,
        ControlPlaneSchemaPool pool)
    {
        if (await pool.TakeAsync(fixture) is { } pooled)
        {
            return new ControlPlaneStateHarness(fixture, pool, PostgresJobSubstrateHarness.Adopt(fixture, pooled));
        }

        var jobs = await PostgresJobSubstrateHarness.CreateAsync(fixture, testClassName);
        foreach (var migration in _migrationResourceNames)
        {
            await fixture.ExecuteDdlUnderLockAsync(
                ReadMigration(migration).Replace("$HonuaSchema$", $"\"{jobs.Schema}\"", StringComparison.Ordinal));
        }

        await pool.RecordFreshAsync(fixture, jobs.Schema);
        return new ControlPlaneStateHarness(fixture, pool, jobs);
    }

    public Task ReplayConfigurationMigrationAsync()
        => ExecuteAsync(ReadMigration("Honua.Server.Migrations.156_CreateConfigurationDocuments.sql")
            .Replace("$HonuaSchema$", $"\"{_jobs.Schema}\"", StringComparison.Ordinal));

    public Task ReplayRevisionMigrationAsync()
        => ExecuteAsync(ReadMigration("Honua.Server.Migrations.212_CreateConfigurationDocumentRevisions.sql")
            .Replace("$HonuaSchema$", $"\"{_jobs.Schema}\"", StringComparison.Ordinal));

    public Task ReplayRevisionWatermarkMigrationAsync()
        => ExecuteAsync(ReadMigration("Honua.Server.Migrations.267_PreserveConfigurationDocumentRevisions.sql")
            .Replace("$HonuaSchema$", $"\"{_jobs.Schema}\"", StringComparison.Ordinal));

    public async Task InstallSceneAndPolicyTablesAsync()
    {
        foreach (var migration in _sceneAndPolicyMigrationResourceNames)
        {
            await ExecuteAsync(ReadMigration(migration)
                .Replace("CREATE SCHEMA IF NOT EXISTS honua;", string.Empty, StringComparison.Ordinal)
                .Replace("honua.", $"\"{_jobs.Schema}\".", StringComparison.Ordinal)
                .Replace("$HonuaSchema$", $"\"{_jobs.Schema}\"", StringComparison.Ordinal));
        }
    }

    public async Task InstallLayerAndServiceTablesAsync()
    {
        foreach (var migration in _layerAndServiceMigrationResourceNames)
        {
            var sql = ReadMigration(migration)
                .Replace("CREATE SCHEMA IF NOT EXISTS honua;", string.Empty, StringComparison.Ordinal)
                .Replace("CREATE SCHEMA IF NOT EXISTS honua_data;", string.Empty, StringComparison.Ordinal)
                .Replace("honua.", $"\"{_jobs.Schema}\".", StringComparison.Ordinal)
                .Replace("$HonuaSchema$", $"\"{_jobs.Schema}\"", StringComparison.Ordinal);
            await ExecuteAsync(UnqualifiedFeaturesTable().Replace(sql, $"\"{_jobs.Schema}\".features"));
        }
    }

    public string Table(string tableName) => _jobs.Database.Table(tableName);

    public Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters) => _jobs.ExecuteAsync(sql, parameters);

    public Task<T?> ScalarAsync<T>(string sql, params NpgsqlParameter[] parameters) => _jobs.ScalarAsync<T>(sql, parameters);

    public PostgresOperationProposalStore CreateProposalStore(IControlPlaneRealtimeWriter? realtime = null)
        => new(new ControlPlaneStorage(_jobs.Database, Leases) { Realtime = realtime }, Options.Create(Retention), NullLogger<PostgresOperationProposalStore>.Instance);

    public PostgresOpsNotificationStore CreateNotificationStore()
        => new(_jobs.Database, Options.Create(Retention));

    public PostgresOperationInstanceStore CreateInstanceStore()
        => new(_jobs.Database, Leases, Options.Create(Retention));

    public PostgresOperationSecretStore CreateSecretStore(
        IDataProtectionProvider dataProtectionProvider, ManagedKeyRingProtection? managedRing = null)
        => new(DataSource, _jobs.Database, new ManagedDataProtection(dataProtectionProvider, managedRing));

    public PostgresWorkflowOperationStore CreateWorkflowOperationStore(IControlPlaneRealtimeWriter? realtime = null)
        => new(
            new ControlPlaneStorage(_jobs.Database, Leases) { Realtime = realtime },
            new WorkflowOperationRetention(Options.Create(Retention), Options.Create(new MetadataReleaseOperationOptions())),
            NullLogger<PostgresWorkflowOperationStore>.Instance);

    public PostgresDataProtectionKeyRepository CreateKeyRepository() => new(DataSource, _jobs.Database);

    // Every node opens what another node protected, as with the shared key ring.
    public PostgresSecurityTokenStore CreateSecurityTokenStore(
        IDataProtectionProvider? keyRing = null, ManagedKeyRingProtection? managedRing = null)
        => new(_jobs.Database, new ManagedDataProtection(keyRing ?? _sharedKeyRing, managedRing));

    public PostgresTokenReplayStore CreateTokenReplayStore() => new(DataSource, _jobs.Database);

    public PostgresIdempotencyReservationStore CreateIdempotencyReservationStore() => new(_jobs.Database);

    public PostgresAuthenticationFailureLedger CreateAuthenticationFailureLedger(
        IOptions<AuthenticationFailureLimiterOptions> options, TimeProvider? timeProvider = null)
        => new(_jobs.Database, options, timeProvider ?? TimeProvider.System);

    public PostgresConfigurationDocuments CreateConfigurationDocuments() => new(_jobs.Database, new ManagedDataProtection(_sharedKeyRing));
    public PostgresConfigurationDocuments CreateConfigurationDocuments(ManagedKeyRingProtection managedRing)
        => new(_jobs.Database, new ManagedDataProtection(_sharedKeyRing, managedRing));
    public PostgresConfigurationDocuments CreateConfigurationDocuments(IDataProtectionProvider keyRing) => new(_jobs.Database, new ManagedDataProtection(keyRing));
    public PostgresConfigurationDocuments CreateConfigurationDocuments(ILogger<PostgresConfigurationDocuments> logger)
        => new(_jobs.Database, new ManagedDataProtection(_sharedKeyRing), logger);
    public JobStoreDatabase Database => _jobs.Database;
    public PostgresOidcProviderStore CreateOidcStore() => new(CreateConfigurationDocuments());
    public Honua.Infrastructure.RateLimiting.PostgresRateLimitCounterStore CreateRateCounterStore() => new(_jobs.Database);
    public PostgresRateLimitPolicyStore CreateRateStore() => new(CreateConfigurationDocuments());
    public PostgresClientCertificateTrustStore CreateTrustStore() => new(CreateConfigurationDocuments());

    public PostgresOAuthClientStore CreateOAuthClientStore() => new(_jobs.Database);

    public PostgresUniversalProgressStore CreateProgressStore() => new(_jobs.Database);

    public PostgresVersionJobStore CreateVersionJobStore()
        => new(_jobs.Database, NullLogger<PostgresVersionJobStore>.Instance);

    public PostgresTileCacheGenerationCheckpointStore CreateTileCheckpointStore()
        => new(_jobs.Database, NullLogger<PostgresTileCacheGenerationCheckpointStore>.Instance);

    public PostgresMcpSessionStore CreateMcpSessionStore() => new(_jobs.Database);

    public PostgresMcpProvenanceReceiptStore CreateMcpProvenanceReceiptStore(TimeProvider? timeProvider = null)
        => new(_jobs.Database, timeProvider);

    public PostgresWfsStoredQueryStore CreateWfsStoredQueryStore() => new(_jobs.Database);

    // Every stored column of the approval tables as text, so a leak through any field is seen.
    public async Task<StoredTextScan> ScanApprovalTablesForAsync(string text)
    {
        var rows = string.Join(
            " UNION ALL ",
            new[] { "operation_proposals", "operation_instances", "operation_secrets", "workflow_operations" }
                .Select(table => $"SELECT stored::text AS stored_text FROM {Table(table)} AS stored"));
        await using var command = DataSource.CreateCommand(
            $"SELECT count(*), count(*) FILTER (WHERE position(@text in stored_text) > 0) FROM ({rows}) AS scanned");
        command.Parameters.Add(new NpgsqlParameter("text", text));
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new StoredTextScan(reader.GetInt64(0), reader.GetInt64(1));
    }

    public string Schema => _jobs.Schema;

    public async ValueTask DisposeAsync()
    {
        // A second dispose must not hand the same schema to the pool twice.
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && !await _pool.TryReturnAsync(_fixture, _jobs.Schema))
        {
            await _jobs.DisposeAsync();
        }
    }

    private static string ReadMigration(string resourceName)
    {
        using var stream = typeof(PostgresFixture).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration '{resourceName}' was not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

internal readonly record struct StoredTextScan(long RowsScanned, long RowsContainingText);

internal sealed class SwitchableWrappingKey : IManagedWrappingKey
{
    private readonly EphemeralWrappingKey _key = new();
    internal bool Online { get; set; } = true;
    public Task<byte[]> WrapAsync(byte[] plaintext, ManagedKeyContext context, CancellationToken cancellationToken)
        => Online ? _key.WrapAsync(plaintext, context, cancellationToken)
            : throw new CryptographicException("test key is offline");

    public Task<byte[]> UnwrapAsync(byte[] ciphertext, ManagedKeyContext context, CancellationToken cancellationToken)
        => Online ? _key.UnwrapAsync(ciphertext, context, cancellationToken)
            : throw new CryptographicException("test key is offline");
}

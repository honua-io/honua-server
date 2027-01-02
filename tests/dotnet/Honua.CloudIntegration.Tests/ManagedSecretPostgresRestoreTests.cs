// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Infrastructure.Configuration;
using Honua.Server.Features.Infrastructure.SecurityState;
using Honua.Server.Features.Operations;
using Honua.Server.Startup;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Honua.CloudIntegration.Tests;

[Trait(CloudIntegrationTraits.Category, CloudIntegrationTraits.LocalSubstrate)]
public sealed class ManagedSecretPostgresRestoreTests(LocalSubstratePostgresFixture postgres)
    : IClassFixture<LocalSubstratePostgresFixture>
{
    private static readonly ConfigurationCollection<string> _configuration =
        new("managed-secret-restore-test", ManagedSecretRestoreJsonContext.Default.String);
    private static readonly SecurityTokenKind[] _bearerKinds =
        [SecurityTokenKind.AdminSession, SecurityTokenKind.PortalRefreshToken, SecurityTokenKind.JobToken, SecurityTokenKind.TemporaryFile];

    [SkippableFact]
    public async Task Restore_IndependentDumpsAndRotatedWrappingKeys_RequireOriginalCustody()
    {
        Skip.IfNot(postgres.Available, "A PostGIS Testcontainer is required for the dump/restore drill.");

        using var custody = new ManagedSecretRestoreCustody();
        var source = await postgres.CreateMigratedServerDatabaseAsync();
        var beforeDump = $"/tmp/honua-before-{Guid.NewGuid():N}.dump";
        var afterDump = $"/tmp/honua-after-{Guid.NewGuid():N}.dump";
        try
        {
            var before = await CaptureAsync(source, custody, new RestoreSnapshot("before", beforeDump));
            await RotateAsync(source, custody);
            var after = await CaptureAsync(source, custody, new RestoreSnapshot("after", afterDump));
            await AssertBothRingKeysReferencedAsync(source, custody);

            await VerifyRestoredAsync(await RestoreAsync(beforeDump), custody, before);
            var restored = await RestoreAsync(afterDump);
            await AssertWrongCustodyRefusedAsync(restored, custody);
            await AssertIncompleteRingRefusedAsync(await RestoreAsync(afterDump), custody);

            custody.Ring.DecryptedVersions.Clear();
            custody.Connections.DecryptedVersions.Clear();
            await VerifyRestoredAsync(restored, custody, before, after);
            custody.Ring.DecryptedVersions.SetEquals([1, 2]).Should().BeTrue();
            custody.Connections.DecryptedVersions.SetEquals([1, 2]).Should().BeTrue();
        }
        finally
        {
            await postgres.ExecInContainerAsync(["rm", "-f", beforeDump, afterDump]);
        }
    }

    [SkippableTheory]
    [InlineData("configuration_documents")]
    [InlineData("configuration_document_revisions")]
    public async Task Validate_DamagedSavedSetting_StartsUnlessAnotherRecordNeedsAMissingKey(string table)
    {
        Skip.IfNot(postgres.Available, "A PostGIS Testcontainer is required.");

        using var custody = new ManagedSecretRestoreCustody();
        var database = await postgres.CreateMigratedServerDatabaseAsync();
        await WriteProtectedRecordsAsync(database, custody);
        await ExecuteAsync(database, $"UPDATE honua.{table} SET payload = '\\x00'");

        await using (var services = CreateServices(database, custody.Open()))
        {
            await ManagedSecretStartup.ValidateAsync(services, CancellationToken.None);
        }

        await ExecuteAsync(database, "DELETE FROM honua.data_protection_keys");
        await AssertRefusedAsync(database, custody.Open(), "the persisted key ring");
    }

    [SkippableFact]
    public async Task Validate_DamagedSecurityToken_IsRefused()
    {
        Skip.IfNot(postgres.Available, "A PostGIS Testcontainer is required.");

        using var custody = new ManagedSecretRestoreCustody();
        var database = await postgres.CreateMigratedServerDatabaseAsync();
        await WriteProtectedRecordsAsync(database, custody);
        await ExecuteAsync(database, "UPDATE honua.security_tokens SET payload = '\\x00' WHERE payload IS NOT NULL");

        await AssertRefusedAsync(database, custody.Open(), "the persisted key ring");
    }

    private static async Task WriteProtectedRecordsAsync(string database, ManagedSecretRestoreCustody custody)
    {
        await using var writer = CreateServices(database, custody.Open());
        await ManagedSecretStartup.ValidateAsync(writer, CancellationToken.None);
        await ManagedSecretStartup.EnsureRingReadyAsync(writer, CancellationToken.None);
        await WriteAsync(writer, "damaged");
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var dataSource = NpgsqlDataSource.Create(database);
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<RestoreSample> CaptureAsync(
        string source, ManagedSecretRestoreCustody custody, RestoreSnapshot snapshot)
    {
        await using var writer = CreateServices(source, custody.Open());
        await ManagedSecretStartup.ValidateAsync(writer, CancellationToken.None);
        await ManagedSecretStartup.EnsureRingReadyAsync(writer, CancellationToken.None);
        var sample = await WriteAsync(writer, snapshot.Suffix);
        await DumpAsync(source, snapshot.Dump);
        return sample;
    }

    private static async Task RotateAsync(string source, ManagedSecretRestoreCustody custody)
    {
        custody.Ring.Rotate();
        custody.Connections.Rotate();
        await using var writer = CreateServices(source, custody.Open());
        await ManagedSecretStartup.ValidateAsync(writer, CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        writer.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
    }

    private static async Task AssertBothRingKeysReferencedAsync(string source, ManagedSecretRestoreCustody custody)
    {
        await using var writer = CreateServices(source, custody.Open());
        var references = await ManagedSecretKeyReferences.ReadAsync(writer.GetRequiredService<NpgsqlDataSource>(),
            writer.GetRequiredService<JobStoreDatabase>(), CancellationToken.None);
        references.KeyIds.Should().HaveCount(2);
    }

    private static async Task AssertWrongCustodyRefusedAsync(string restored, ManagedSecretRestoreCustody custody)
    {
        using var wrong = new ManagedSecretRestoreCustody.RetainedKey();
        await AssertRefusedAsync(restored, new(wrong.Open(), custody.Connections.Open()), "the persisted key ring");
        await AssertRefusedAsync(restored, new(custody.Ring.Open(), wrong.Open()), "the saved-connection ciphertext");
        await AssertRefusedAsync(restored, new(custody.Ring.OpenDenied(), custody.Connections.Open()),
            "the configured key-ring wrapping key");
    }

    private static async Task AssertIncompleteRingRefusedAsync(string restored, ManagedSecretRestoreCustody custody)
    {
        await using var dataSource = NpgsqlDataSource.Create(restored);
        await using var removeOtherSecrets = dataSource.CreateCommand("""
            DELETE FROM honua.operation_secrets;
            DELETE FROM honua.configuration_documents;
            DELETE FROM honua.configuration_document_revisions;
            DELETE FROM honua.data_connections;
            DELETE FROM honua.security_tokens;
            DELETE FROM honua.data_protection_keys
                WHERE key_sequence = (SELECT min(key_sequence) FROM honua.data_protection_keys);
            """);
        await removeOtherSecrets.ExecuteNonQueryAsync();
        await AssertRefusedAsync(restored, custody.Open(), "the persisted key ring");

        await using var removeRing = dataSource.CreateCommand("DELETE FROM honua.data_protection_keys");
        await removeRing.ExecuteNonQueryAsync();
        await AssertRefusedAsync(restored, custody.Open(), "the persisted key ring");
    }

    private Task DumpAsync(string connectionString, string dump)
        => RunPostgresToolAsync(connectionString, "pg_dump", "--format=custom", "--file", dump);

    private async Task<string> RestoreAsync(string dump)
    {
        var connectionString = await postgres.CreateFreshDatabaseAsync();
        await RunPostgresToolAsync(connectionString, "pg_restore", "--no-owner", "--exit-on-error", dump);
        return connectionString;
    }

    private async Task RunPostgresToolAsync(string connectionString, string tool, params string[] arguments)
    {
        var database = new NpgsqlConnectionStringBuilder(connectionString);
        var result = await postgres.ExecInContainerAsync([
            "env", $"PGPASSWORD={database.Password}", tool, "--host", "127.0.0.1",
            "--username", database.Username!, "--dbname", database.Database!, .. arguments
        ]);
        result.ExitCode.Should().Be(0, "{0} must succeed: {1}", tool, result.Stderr);
    }

    private static ServiceProvider CreateServices(string connectionString, ManagedSecretRestoreCustody.Keys keys)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<JobStoreOptions>();
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        services.AddSingleton(sp => new JobStoreDatabase(sp.GetRequiredService<NpgsqlDataSource>())
        {
            Secrets = new DataProtectionExecutionJobSecrets(sp)
        });
        services.AddSingleton<PostgresExecutionJobStore>();
        ManagedKeyRingProtection.Register(services, _ => keys.Ring);
        ManagedKeyRingProtection.RegisterPostgresRepository(services);
        services.AddSingleton(_ => new ManagedConnectionEncryptionService(keys.Connections));
        services.AddSingleton<ManagedDataProtection>();
        services.AddSingleton<PostgresConfigurationDocuments>();
        services.AddSingleton<PostgresOperationSecretStore>();
        services.AddSingleton<ISecurityTokenStore, PostgresSecurityTokenStore>();
        services.AddSingleton<PortalOAuthStore>();
        return services.BuildServiceProvider();
    }

    private static async Task<RestoreSample> WriteAsync(IServiceProvider services, string suffix)
    {
        var sample = new RestoreSample(suffix, Guid.NewGuid());
        await WriteSavedConnectionAsync(services, sample);
        await WriteExecutionJobAsync(services.GetRequiredService<PostgresExecutionJobStore>(), sample);
        await WriteCredentialsAsync(services, suffix);

        var documents = services.GetRequiredService<PostgresConfigurationDocuments>();
        (await documents.WriteAsync(_configuration, new(suffix, 0, sample.ConfigValue), CancellationToken.None))
            .Should().BeTrue();

        var secrets = services.GetRequiredService<PostgresOperationSecretStore>();
        return sample with
        {
            OperationSecret = secrets.Store(sample.Binding, "credential", sample.SecretValue, TimeSpan.FromHours(1)),
            RevokedOperationSecret = secrets.Store(sample.Binding, "revoked", sample.SecretValue, TimeSpan.FromHours(1))
        };
    }

    private static async Task WriteSavedConnectionAsync(IServiceProvider services, RestoreSample sample)
    {
        var encryption = services.GetRequiredService<ManagedConnectionEncryptionService>();
        var encrypted = await encryption.EncryptConnectionStringAsync(sample.ConnectionId, sample.ConnectionString);
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            INSERT INTO honua.data_connections
                (connection_id, name, host, database_name, username, connection_string_encrypted, encryption_key_version)
            VALUES (@id, @name, 'db', 'demo', 'demo', @encrypted, @version)
            """);
        command.Parameters.AddWithValue("id", sample.ConnectionId);
        command.Parameters.AddWithValue("name", sample.Suffix);
        command.Parameters.AddWithValue("encrypted", encrypted);
        command.Parameters.AddWithValue("version", await encryption.GetCurrentKeyVersionAsync());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WriteExecutionJobAsync(PostgresExecutionJobStore jobs, RestoreSample sample)
    {
        var createdAt = DateTimeOffset.UtcNow;
        (await jobs.TryCreateAsync(new ExecutionJobRecord
        {
            OperationId = sample.ExecutionJobId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "operator",
                SubmitterSecurityContext = new JobSecurityContext("operator", "public", [])
            },
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = ExecutionJobRow.LocalBackend,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "managed-secret-restore-test",
                Parameters = new Dictionary<string, string> { [ExecutionJobSecretParameters.JobToken] = sample.JobToken }
            }
        })).Should().BeTrue();
    }

    private static async Task VerifyRestoredAsync(
        string destination, ManagedSecretRestoreCustody custody, params RestoreSample[] samples)
    {
        // A cold reader uses a new workload handle for each retained managed key.
        await using var reader = CreateServices(destination, custody.Open());
        await ManagedSecretStartup.ValidateAsync(reader, CancellationToken.None);
        await ManagedSecretStartup.EnsureRingReadyAsync(reader, CancellationToken.None);
        var dataSource = reader.GetRequiredService<NpgsqlDataSource>();
        var encryption = reader.GetRequiredService<ManagedConnectionEncryptionService>();
        var config = reader.GetRequiredService<PostgresConfigurationDocuments>();
        var secrets = reader.GetRequiredService<PostgresOperationSecretStore>();
        var jobs = reader.GetRequiredService<PostgresExecutionJobStore>();
        foreach (var sample in samples)
        {
            await using var command = dataSource.CreateCommand("""
                SELECT connection_string_encrypted, encryption_key_version
                FROM honua.data_connections WHERE connection_id = @id
                """);
            command.Parameters.AddWithValue("id", sample.ConnectionId);
            await using var rows = await command.ExecuteReaderAsync();
            (await rows.ReadAsync()).Should().BeTrue();
            (await encryption.DecryptConnectionStringAsync(sample.ConnectionId, rows.GetFieldValue<byte[]>(0),
                rows.GetInt32(1))).Should().Be(sample.ConnectionString);

            (await config.FindAsync(_configuration, sample.Suffix, CancellationToken.None))!
                .Value.Should().Be(sample.ConfigValue);
            secrets.Consume(sample.OperationSecret!, sample.Binding).Should().Be(sample.SecretValue);
            var job = await jobs.GetAsync(sample.ExecutionJobId);
            job.Should().NotBeNull();
            job!.Audit.SubmitterSecurityContext.Should().NotBeNull();
            job.Audit.SubmitterSecurityContext!.PrincipalId.Should().Be("operator");
            job.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(sample.JobToken);
        }

        await VerifyRestoredCredentialsAsync(reader, samples);
    }

    private static async Task WriteCredentialsAsync(IServiceProvider services, string suffix)
    {
        var store = services.GetRequiredService<ISecurityTokenStore>();
        foreach (var kind in _bearerKinds)
        {
            await store.StoreAsync(new SecurityTokenKey(kind, suffix), "restore-credential"u8.ToArray(),
                TimeSpan.FromHours(1), CancellationToken.None);
        }

        await services.GetRequiredService<PortalOAuthStore>().RevokePrincipalAsync(suffix, CancellationToken.None);
    }

    private static async Task VerifyRestoredCredentialsAsync(IServiceProvider services, RestoreSample[] samples)
    {
        var store = services.GetRequiredService<ISecurityTokenStore>();
        var handles = samples
            .SelectMany(static sample => _bearerKinds.Select(kind => new SecurityTokenKey(kind, sample.Suffix)))
            .ToArray();
        foreach (var handle in handles)
        {
            await AssertCredentialPresentAsync(store, handle);
        }

        var commands = new RestoreCredentialCommands(JobStoreDatabase.DefaultSchemaName);
        var dataSource = services.GetRequiredService<NpgsqlDataSource>();
        await using var count = dataSource.CreateCommand(commands.CountSql);
        (await count.ExecuteScalarAsync()).Should().Be((long)(handles.Length + samples.Length));
        await using var scrub = dataSource.CreateCommand(commands.DeleteSql);
        await scrub.ExecuteNonQueryAsync();
        (await count.ExecuteScalarAsync()).Should().Be(0L);

        foreach (var handle in handles)
        {
            (await store.FindAsync(handle, CancellationToken.None)).Should().BeNull();
        }

        var portal = services.GetRequiredService<PortalOAuthStore>();
        var secrets = services.GetRequiredService<PostgresOperationSecretStore>();
        foreach (var sample in samples)
        {
            secrets.Consume(sample.RevokedOperationSecret!, sample.Binding).Should().BeNull();
            (await portal.IsPrincipalRefreshRevokedAsync(sample.Suffix, DateTimeOffset.UnixEpoch, CancellationToken.None))
                .Should().BeTrue();
        }
    }

    private static async Task AssertCredentialPresentAsync(ISecurityTokenStore store, SecurityTokenKey key)
    {
        var restored = await store.FindAsync(key, CancellationToken.None);
        restored.Should().NotBeNull();
        restored!.Payload.Should().Equal("restore-credential"u8.ToArray());
    }

    private static async Task AssertRefusedAsync(
        string destination, ManagedSecretRestoreCustody.Keys keys, string step)
    {
        await using var reader = CreateServices(destination, keys);
        var dataSource = reader.GetRequiredService<NpgsqlDataSource>();
        var countsBefore = await ReadStorageCountsAsync(dataSource);
        var refusal = () => ManagedSecretStartup.ValidateAsync(reader, CancellationToken.None);
        await refusal.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{step}*");
        (await ReadStorageCountsAsync(dataSource)).Should().Equal(countsBefore);
    }

    private static async Task<List<long>> ReadStorageCountsAsync(NpgsqlDataSource dataSource)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT count(*) FROM honua.data_protection_keys
            UNION ALL SELECT count(*) FROM honua.data_connections
            UNION ALL SELECT count(*) FROM honua.configuration_documents
            UNION ALL SELECT count(*) FROM honua.operation_secrets
            UNION ALL SELECT count(*) FROM honua.execution_jobs
            UNION ALL SELECT count(*) FROM honua.security_tokens
            """);
        await using var rows = await command.ExecuteReaderAsync();
        var counts = new List<long>();
        while (await rows.ReadAsync())
        {
            counts.Add(rows.GetInt64(0));
        }
        return counts;
    }

    private sealed record RestoreSnapshot(string Suffix, string Dump);

    private sealed record RestoreSample(string Suffix, Guid ConnectionId)
    {
        public OperationSecretReference? OperationSecret { get; init; }
        public OperationSecretReference? RevokedOperationSecret { get; init; }
        public string ConnectionString => $"Host=db;Database=demo;Username=demo;Password=connection-{Suffix}";
        public string ConfigValue => $"configuration-{Suffix}";
        public OperationSecretBinding Binding => new($"restore-{Suffix}", "admin.connection.create", "operator", "public");
        public string SecretValue => $"secret-{Suffix}";
        public string ExecutionJobId => $"restore-job-{Suffix}";
        public string JobToken => $"job-token-{Suffix}";
    }
}

[JsonSerializable(typeof(string))]
internal sealed partial class ManagedSecretRestoreJsonContext : JsonSerializerContext;

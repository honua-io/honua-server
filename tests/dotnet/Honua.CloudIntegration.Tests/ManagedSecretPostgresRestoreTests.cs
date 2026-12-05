// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text.Json.Serialization;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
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

    [SkippableFact]
    public async Task Restore_IndependentDumpsAndRotatedWrappingKeys_RequireOriginalCustody()
    {
        Skip.IfNot(postgres.Available, "A PostGIS Testcontainer is required for the dump/restore drill.");

        using var ring = new RetainedKey();
        using var connections = new RetainedKey();
        var source = await postgres.CreateMigratedServerDatabaseAsync();
        var beforeDump = $"/tmp/honua-before-{Guid.NewGuid():N}.dump";
        var afterDump = $"/tmp/honua-after-{Guid.NewGuid():N}.dump";
        try
        {
            RestoreSample before;
            await using (var writer = CreateServices(source, ring.Open(), connections.Open()))
            {
                await ManagedSecretStartup.ValidateAsync(writer, CancellationToken.None);
                await ManagedSecretStartup.EnsureRingReadyAsync(writer, CancellationToken.None);
                before = await WriteAsync(writer, "before");
            }
            await DumpAsync(source, beforeDump);

            ring.Rotate();
            connections.Rotate();
            await using (var writer = CreateServices(source, ring.Open(), connections.Open()))
            {
                await ManagedSecretStartup.ValidateAsync(writer, CancellationToken.None);
                var now = DateTimeOffset.UtcNow;
                writer.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
            }

            RestoreSample after;
            await using (var writer = CreateServices(source, ring.Open(), connections.Open()))
            {
                await ManagedSecretStartup.EnsureRingReadyAsync(writer, CancellationToken.None);
                after = await WriteAsync(writer, "after");
                var references = await ManagedSecretKeyReferences.ReadAsync(writer.GetRequiredService<NpgsqlDataSource>(),
                    writer.GetRequiredService<JobStoreDatabase>(), CancellationToken.None);
                references.KeyIds.Should().HaveCount(2);
            }
            await DumpAsync(source, afterDump);

            var beforeRestore = await RestoreAsync(beforeDump);
            await VerifyRestoredAsync(beforeRestore, ring, connections, before);
            var afterRestore = await RestoreAsync(afterDump);

            using var wrong = new RetainedKey();
            await AssertRefusedAsync(afterRestore, wrong.Open(), connections.Open(), "the persisted key ring");
            await AssertRefusedAsync(afterRestore, ring.Open(), wrong.Open(), "the saved-connection ciphertext");
            await AssertRefusedAsync(afterRestore, ring.Open(allow: false), connections.Open(),
                "the configured key-ring wrapping key");

            var jobsOnly = await RestoreAsync(afterDump);
            await using (var dataSource = NpgsqlDataSource.Create(jobsOnly))
            {
                await using var removeOtherSecrets = dataSource.CreateCommand("""
                    DELETE FROM honua.operation_secrets;
                    DELETE FROM honua.configuration_documents;
                    DELETE FROM honua.configuration_document_revisions;
                    DELETE FROM honua.data_connections;
                    DELETE FROM honua.data_protection_keys
                        WHERE key_sequence = (SELECT min(key_sequence) FROM honua.data_protection_keys);
                    """);
                await removeOtherSecrets.ExecuteNonQueryAsync();
                await AssertRefusedAsync(jobsOnly, ring.Open(), connections.Open(), "the persisted key ring");

                await using var removeRing = dataSource.CreateCommand("DELETE FROM honua.data_protection_keys");
                await removeRing.ExecuteNonQueryAsync();
                await AssertRefusedAsync(jobsOnly, ring.Open(), connections.Open(), "the persisted key ring");
            }

            ring.DecryptedVersions.Clear();
            connections.DecryptedVersions.Clear();
            await VerifyRestoredAsync(afterRestore, ring, connections, before, after);
            ring.DecryptedVersions.Should().BeEquivalentTo(new byte[] { 1, 2 });
            connections.DecryptedVersions.Should().BeEquivalentTo(new byte[] { 1, 2 });
        }
        finally
        {
            await postgres.ExecInContainerAsync(["rm", "-f", beforeDump, afterDump]);
        }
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

    private static ServiceProvider CreateServices(
        string connectionString, IManagedWrappingKey ring, IManagedWrappingKey connections)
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
        ManagedKeyRingProtection.Register(services, _ => ring);
        ManagedKeyRingProtection.RegisterPostgresRepository(services);
        services.AddSingleton(_ => new ManagedConnectionEncryptionService(connections));
        services.AddSingleton<PostgresConfigurationDocuments>();
        services.AddSingleton<PostgresOperationSecretStore>();
        return services.BuildServiceProvider();
    }

    private static async Task<RestoreSample> WriteAsync(IServiceProvider services, string suffix)
    {
        var encryption = services.GetRequiredService<ManagedConnectionEncryptionService>();
        var connectionId = Guid.NewGuid();
        var connectionString = $"Host=db;Database=demo;Username=demo;Password=connection-{suffix}";
        var encrypted = await encryption.EncryptConnectionStringAsync(connectionId, connectionString);
        await using var command = services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            INSERT INTO honua.data_connections
                (connection_id, name, host, database_name, username, connection_string_encrypted, encryption_key_version)
            VALUES (@id, @name, 'db', 'demo', 'demo', @encrypted, @version)
            """);
        command.Parameters.AddWithValue("id", connectionId);
        command.Parameters.AddWithValue("name", suffix);
        command.Parameters.AddWithValue("encrypted", encrypted);
        command.Parameters.AddWithValue("version", await encryption.GetCurrentKeyVersionAsync());
        await command.ExecuteNonQueryAsync();

        var documents = services.GetRequiredService<PostgresConfigurationDocuments>();
        var configValue = $"configuration-{suffix}";
        (await documents.WriteAsync(_configuration, new(suffix, 0, configValue), CancellationToken.None))
            .Should().BeTrue();

        var binding = new OperationSecretBinding($"restore-{suffix}", "admin.connection.create", "operator", "public");
        var secretValue = $"secret-{suffix}";
        var operationSecret = services.GetRequiredService<PostgresOperationSecretStore>()
            .Store(binding, "credential", secretValue, TimeSpan.FromHours(1));

        var executionJobId = $"restore-job-{suffix}";
        var jobToken = $"job-token-{suffix}";
        var createdAt = DateTimeOffset.UtcNow;
        (await services.GetRequiredService<PostgresExecutionJobStore>().TryCreateAsync(new ExecutionJobRecord
        {
            OperationId = executionJobId,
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
                Parameters = new Dictionary<string, string> { [ExecutionJobSecretParameters.JobToken] = jobToken }
            }
        })).Should().BeTrue();

        return new(suffix, connectionId, connectionString, configValue, operationSecret, binding, secretValue,
            executionJobId, jobToken);
    }

    private static async Task VerifyRestoredAsync(
        string destination, RetainedKey ring, RetainedKey connections, params RestoreSample[] samples)
    {
        // A cold reader uses a new workload handle for each retained managed key.
        await using var reader = CreateServices(destination, ring.Open(), connections.Open());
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
            secrets.Consume(sample.OperationSecret, sample.Binding).Should().Be(sample.SecretValue);
            var job = await jobs.GetAsync(sample.ExecutionJobId);
            job.Should().NotBeNull();
            job!.Audit.SubmitterSecurityContext.Should().NotBeNull();
            job.Audit.SubmitterSecurityContext!.PrincipalId.Should().Be("operator");
            job.Spec.Parameters[ExecutionJobSecretParameters.JobToken].Should().Be(sample.JobToken);
        }
    }

    private static async Task AssertRefusedAsync(
        string destination, IManagedWrappingKey ring, IManagedWrappingKey connections, string step)
    {
        await using var reader = CreateServices(destination, ring, connections);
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
            """);
        await using var rows = await command.ExecuteReaderAsync();
        var counts = new List<long>();
        while (await rows.ReadAsync())
        {
            counts.Add(rows.GetInt64(0));
        }
        return counts;
    }

    private sealed record RestoreSample(
        string Suffix, Guid ConnectionId, string ConnectionString, string ConfigValue,
        OperationSecretReference OperationSecret, OperationSecretBinding Binding, string SecretValue,
        string ExecutionJobId, string JobToken);

    // Models a key service that retains managed key versions independently of the database.
    // Each handle represents a separate workload credential session.
    private sealed class RetainedKey : IDisposable
    {
        private readonly List<byte[]> _keys = [RandomNumberGenerator.GetBytes(32)];

        public HashSet<byte> DecryptedVersions { get; } = [];

        public IManagedWrappingKey Open(bool allow = true) => new Handle(this, allow);

        public void Rotate() => _keys.Add(RandomNumberGenerator.GetBytes(32));

        public void Dispose()
        {
            foreach (var key in _keys)
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        private sealed class Handle(RetainedKey custody, bool allowed) : IManagedWrappingKey
        {
            public Task<byte[]> WrapAsync(byte[] plaintext, string purpose, string? connectionId,
                CancellationToken cancellationToken)
            {
                RequireAccess(cancellationToken);
                var version = checked((byte)custody._keys.Count);
                using var algorithm = Aes.Create();
                algorithm.Key = custody._keys[version - 1];
                return Task.FromResult<byte[]>([version, .. algorithm.EncryptKeyWrapPadded(plaintext)]);
            }

            public Task<byte[]> UnwrapAsync(byte[] ciphertext, string purpose, string? connectionId,
                CancellationToken cancellationToken)
            {
                RequireAccess(cancellationToken);
                var version = ciphertext[0];
                using var algorithm = Aes.Create();
                algorithm.Key = custody._keys[version - 1];
                var plaintext = algorithm.DecryptKeyWrapPadded(ciphertext.AsSpan(1));
                custody.DecryptedVersions.Add(version);
                return Task.FromResult(plaintext);
            }

            private void RequireAccess(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!allowed)
                {
                    throw new CryptographicException("The workload identity cannot access this key.");
                }
            }
        }
    }
}

[JsonSerializable(typeof(string))]
internal sealed partial class ManagedSecretRestoreJsonContext : JsonSerializerContext;

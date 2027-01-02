// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Startup;

internal static class ManagedSecretStartup
{
    internal readonly record struct PostgreSqlTarget(string ConnectionString, string? Schema, ILogger Logger);

    private readonly record struct Storage(
        NpgsqlDataSource DataSource, JobStoreDatabase Database, PostgresDataProtectionKeyRepository Repository)
    {
        public required ILogger Logger { get; init; }
    }

    private readonly record struct Keys(ManagedKeyRingProtection Ring, ManagedConnectionEncryptionService Connections);

    public static ManagedKeyProviderSettings ReadSettings(IConfiguration configuration, ManagedKeyRequirement requirement)
    {
        var composesPostgres = SystemDatabaseComposition.PrimaryProviderComposesIt(configuration);
        var settings = ManagedKeyProviderSettings.ReadServer(configuration,
            composesPostgres ? requirement : ManagedKeyRequirement.AllowEphemeral);
        if (settings.IsManaged && !composesPostgres)
        {
            throw new InvalidOperationException("Managed key storage requires a PostgreSQL system database.");
        }

        return settings;
    }

    public static void Configure(IServiceCollection services, ManagedKeyProviderSettings settings)
    {
        if (settings.IsManaged)
        {
            ManagedKeyRingProtection.Register(services, _ => settings.CreateKeyRingKey(CreateAwsKey));
            ManagedKeyRingProtection.RegisterPostgresRepository(services);
            services.AddSingleton(sp => new DeferredDatabaseRecoveryCheck(
                ct => ValidateAsync(sp, ct), DeferredDatabaseRecoveryStage.PreMigration));
            services.AddSingleton(sp => new DeferredDatabaseRecoveryCheck(ct => EnsureRingReadyAsync(sp, ct)));
        }
        else
        {
            services.AddDataProtection().SetApplicationName(ManagedKeyRingProtection.ApplicationName)
                .UseEphemeralDataProtectionProvider();
        }

        services.AddSingleton(_ => new ManagedConnectionEncryptionService(settings.CreateConnectionKey(CreateAwsKey)));
        services.TryAddSingleton<IConnectionEncryptionService>(sp => sp.GetRequiredService<ManagedConnectionEncryptionService>());
    }

    internal const string ProcessLocalKeysRefusal =
        "Startup refused: this database holds protected records (saved connections, sign-in providers, policies, " +
        "sessions or job secrets) written under earlier process-local keys, which are new on every start, so no " +
        "key can read them now. Start from an empty database, and configure Operations:SecretChannel:KeyRingProvider " +
        "(see .env.production.example) before saving data that must survive a restart or restore.";

    public static void RegisterProcessLocalKeyGuard(IServiceCollection services)
        => services.AddSingleton(sp => new DeferredDatabaseRecoveryCheck(
            ct => RefuseProcessLocalKeysOverProtectedRecordsAsync(sp, ct), DeferredDatabaseRecoveryStage.PreMigration));

    // Process-local keys are new on every start, so any protected record already in the database is unreadable.
    public static Task RefuseProcessLocalKeysOverProtectedRecordsAsync(IServiceProvider services, CancellationToken token)
        => ValidateStepAsync("the protected records under process-local keys", async ct =>
        {
            if (services.GetService<NpgsqlDataSource>() is not { } dataSource
                || services.GetService<JobStoreDatabase>() is not { } database)
            {
                return;
            }

            var references = await ManagedSecretKeyReferences.ReadAsync(dataSource, database, ct).ConfigureAwait(false);
            if (references.KeyIds.Count > 0 || references.DamagedSettings.Count > 0
                || await HasSavedConnectionCiphertextAsync(dataSource, ct).ConfigureAwait(false))
            {
                throw new ProcessLocalKeysRefusedException();
            }
        }, token);

    public static async Task ValidateAsync(IServiceProvider services, CancellationToken token)
    {
        try
        {
            var storage = new Storage(services.GetRequiredService<NpgsqlDataSource>(),
                services.GetRequiredService<JobStoreDatabase>(),
                services.GetRequiredService<PostgresDataProtectionKeyRepository>())
            {
                Logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ManagedSecretStartup))
            };
            var keys = new Keys(services.GetRequiredService<ManagedKeyRingProtection>(),
                services.GetRequiredService<ManagedConnectionEncryptionService>());
            await ValidateAsync(storage, keys, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException
            and not ManagedSecretValidationException and not DeferredDatabaseUnavailableException)
        {
            throw new ManagedSecretValidationException("the PostgreSQL storage or managed provider configuration");
        }
    }

    public static async Task VerifyReplacementKeyRingAsync(ManagedKeyProviderSettings settings, CancellationToken token)
    {
        using var ring = new ManagedKeyRingProtection(settings.CreateKeyRingKey(CreateAwsKey));
        await ValidateStepAsync("the configured key-ring wrapping key", ring.VerifyKeyAsync, token).ConfigureAwait(false);
    }

    public static async Task ValidateMigrationsAsync(
        ManagedKeyProviderSettings settings, PostgreSqlTarget target, CancellationToken token)
    {
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(target.ConnectionString);
            var database = new JobStoreDatabase(dataSource, target.Schema);
            using var ring = new ManagedKeyRingProtection(settings.CreateKeyRingKey(CreateAwsKey));
            using var saved = new ManagedConnectionEncryptionService(settings.CreateConnectionKey(CreateAwsKey));
            var storage = new Storage(dataSource, database, new PostgresDataProtectionKeyRepository(dataSource, database))
            {
                Logger = target.Logger
            };
            await ValidateAsync(storage, new Keys(ring, saved), token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException
            and not ManagedSecretValidationException and not DeferredDatabaseUnavailableException)
        {
            throw new ManagedSecretValidationException("the PostgreSQL storage or managed provider configuration");
        }
    }

    private static async Task ValidateAsync(Storage storage, Keys keys, CancellationToken token)
    {
        await ValidateStepAsync("the configured key-ring wrapping key", keys.Ring.VerifyKeyAsync, token).ConfigureAwait(false);
        await ValidateStepAsync("the configured saved-connection wrapping key", keys.Connections.VerifyKeyAsync, token)
            .ConfigureAwait(false);
        await ValidateStepAsync("the persisted key ring", async ct =>
        {
            // Read references first. A writer publishes a new key before persisting its ciphertext.
            var references = await ManagedSecretKeyReferences.ReadAsync(storage.DataSource, storage.Database, ct).ConfigureAwait(false);
            foreach (var damaged in references.DamagedSettings)
            {
                ManagedSecretStartupLog.DamagedSettingSkipped(storage.Logger, damaged.Copy, damaged.Kind, damaged.Key);
            }

            var entries = await storage.Repository.ReadAllElementsIfPresentAsync(ct).ConfigureAwait(false);
            await ManagedKeyRingProtection.ValidateAsync(entries, keys.Ring, ct).ConfigureAwait(false);
            var keyIds = entries.Where(entry => entry.Name == "key")
                .Select(entry => Guid.Parse((string?)entry.Attribute("id") ?? string.Empty))
                .ToHashSet();
            if (!references.KeyIds.IsSubsetOf(keyIds) || keyIds.Count == 0 && references.HasExecutionJobs)
            {
                throw new InvalidOperationException("The protected records require the original key ring.");
            }
        }, token).ConfigureAwait(false);
        await ValidateStepAsync("the saved-connection ciphertext",
            ct => ValidateSavedConnectionsAsync(storage.DataSource, keys.Connections, ct), token).ConfigureAwait(false);
    }

    public static Task EnsureRingReadyAsync(IServiceProvider services, CancellationToken token)
        => ValidateStepAsync("the persisted key ring after migration", async ct =>
        {
            var repository = services.GetRequiredService<PostgresDataProtectionKeyRepository>();
            _ = await repository.ReadAllElementsAsync(ct).ConfigureAwait(false);
            var protector = services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("Honua.Server.ManagedKeyStartup.v1");
            const string challenge = "Startup";
            if (!string.Equals(protector.Unprotect(protector.Protect(challenge)), challenge, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Data Protection key ring verification failed.");
            }
        }, token);

    private static async Task ValidateSavedConnectionsAsync(NpgsqlDataSource dataSource,
        ManagedConnectionEncryptionService saved, CancellationToken token)
    {
        try
        {
            await using var command = dataSource.CreateCommand("""
                SELECT connection_id, connection_string_encrypted, encryption_key_version
                FROM honua.data_connections
                WHERE connection_string_encrypted IS NOT NULL
                """);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                var encrypted = new SavedConnectionCiphertext(reader.GetGuid(0), reader.GetFieldValue<byte[]>(1), reader.GetInt32(2));
                await saved.ValidatePersistedAsync(encrypted, token)
                    .ConfigureAwait(false);
            }
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            // A new database has no saved connections before migrations run.
        }
    }

    private static async Task<bool> HasSavedConnectionCiphertextAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        try
        {
            await using var command = dataSource.CreateCommand(
                "SELECT EXISTS (SELECT 1 FROM honua.data_connections WHERE connection_string_encrypted IS NOT NULL)");
            return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            return false;
        }
    }

    private static async Task ValidateStepAsync(string operation, Func<CancellationToken, Task> validate, CancellationToken token)
    {
        try
        {
            await validate(token).ConfigureAwait(false);
        }
        catch (ProcessLocalKeysRefusedException)
        {
            throw;
        }
        catch (Exception error) when (StartupDatabaseResilience.IsTransientDatabaseConnectivityError(error))
        {
            throw new DeferredDatabaseUnavailableException(StartupDatabaseResilience.DescribeFailureClass(error));
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new ManagedSecretValidationException(operation);
        }
    }

    private static IManagedWrappingKey CreateAwsKey(string arn, IEnumerable<string>? allowedDecryptKeyArns)
    {
#if !HONUA_EXCLUDE_AWS
        return Honua.Aws.Security.AwsKmsWrappingKey.Create(arn, allowedDecryptKeyArns);
#else
        throw new InvalidOperationException("This server build does not include AWS KMS support.");
#endif
    }

    private sealed class ProcessLocalKeysRefusedException() : InvalidOperationException(ProcessLocalKeysRefusal);

    private sealed class ManagedSecretValidationException(string operation)
        : InvalidOperationException($"Managed-key startup validation could not verify {operation}. Check workload identity and use the original managed wrapping keys when restoring a database.");
}

internal static partial class ManagedSecretStartupLog
{
    [LoggerMessage(Level = LogLevel.Error,
        Message = "The {Copy} copy of saved setting {Kind}/{Key} is damaged and cannot be read. The server starts without it.")]
    public static partial void DamagedSettingSkipped(ILogger logger, SavedSettingCopy copy, string kind, string key);
}

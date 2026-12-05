// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Startup;

internal static class ManagedSecretStartup
{
    public static ManagedKeyProviderSettings ReadSettings(IConfiguration configuration, bool allowEphemeral)
    {
        var composesPostgres = SystemDatabaseComposition.PrimaryProviderComposesIt(configuration);
        var settings = ManagedKeyProviderSettings.Read(configuration, allowEphemeral || !composesPostgres);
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
        }
        else
        {
            services.AddDataProtection().SetApplicationName(ManagedKeyRingProtection.ApplicationName)
                .UseEphemeralDataProtectionProvider();
        }

        services.AddSingleton(_ => new ManagedConnectionEncryptionService(settings.CreateConnectionKey(CreateAwsKey)));
        services.TryAddSingleton<IConnectionEncryptionService>(sp => sp.GetRequiredService<ManagedConnectionEncryptionService>());
    }

    public static async Task ValidateAsync(IServiceProvider services, CancellationToken token)
    {
        try
        {
            await ValidateAsync(services.GetRequiredService<NpgsqlDataSource>(),
                services.GetRequiredService<JobStoreDatabase>(),
                services.GetRequiredService<PostgresDataProtectionKeyRepository>(),
                services.GetRequiredService<ManagedKeyRingProtection>(),
                services.GetRequiredService<ManagedConnectionEncryptionService>(), token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException
            and not ManagedSecretValidationException)
        {
            throw new ManagedSecretValidationException("the PostgreSQL storage or managed provider configuration");
        }
    }

    public static async Task ValidateMigrationsAsync(ManagedKeyProviderSettings settings, IConfiguration configuration,
        string connectionString, CancellationToken token)
    {
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            var database = new JobStoreDatabase(dataSource, configuration["Database:Schema"]);
            using var ring = new ManagedKeyRingProtection(settings.CreateKeyRingKey(CreateAwsKey));
            using var saved = new ManagedConnectionEncryptionService(settings.CreateConnectionKey(CreateAwsKey));
            await ValidateAsync(dataSource, database, new PostgresDataProtectionKeyRepository(dataSource, database),
                ring, saved, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException
            and not ManagedSecretValidationException)
        {
            throw new ManagedSecretValidationException("the PostgreSQL storage or managed provider configuration");
        }
    }

    internal static async Task ValidateAsync(NpgsqlDataSource dataSource, JobStoreDatabase database,
        PostgresDataProtectionKeyRepository repository, ManagedKeyRingProtection ring,
        ManagedConnectionEncryptionService saved, CancellationToken token)
    {
        await ValidateStepAsync("the configured key-ring wrapping key", ring.VerifyKeyAsync, token).ConfigureAwait(false);
        await ValidateStepAsync("the configured saved-connection wrapping key", saved.VerifyKeyAsync, token)
            .ConfigureAwait(false);
        await ValidateStepAsync("the persisted key ring", async ct =>
        {
            var entries = await repository.ReadAllElementsAsync(allowMissing: true, ct).ConfigureAwait(false);
            await ManagedKeyRingProtection.ValidateAsync(entries, ring, ct).ConfigureAwait(false);
            if (!entries.Any(entry => entry.Name == "key")
                && (await HasProtectedRowsAsync(dataSource, database.Table("operation_secrets"), ct).ConfigureAwait(false)
                    || await HasProtectedRowsAsync(dataSource, database.Table("configuration_documents"), ct).ConfigureAwait(false)
                    || await HasProtectedRowsAsync(dataSource, database.Table("configuration_document_revisions"), ct)
                        .ConfigureAwait(false)))
            {
                throw new InvalidOperationException("The protected records require the original key ring.");
            }
        }, token).ConfigureAwait(false);
        await ValidateStepAsync("the saved-connection ciphertext",
            ct => ValidateSavedConnectionsAsync(dataSource, saved, ct), token).ConfigureAwait(false);
    }

    public static Task EnsureRingReadyAsync(IServiceProvider services, CancellationToken token)
        => ValidateStepAsync("the persisted key ring after migration", async ct =>
        {
            var repository = services.GetRequiredService<PostgresDataProtectionKeyRepository>();
            _ = await repository.ReadAllElementsAsync(allowMissing: false, ct).ConfigureAwait(false);
            var protector = services.GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("Honua.Server.ManagedKeyStartup.v1");
            const string challenge = "Startup";
            if (!string.Equals(protector.Unprotect(protector.Protect(challenge)), challenge, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Data Protection key ring verification failed.");
            }
        }, token);

    private static async Task<bool> HasProtectedRowsAsync(NpgsqlDataSource dataSource, string table,
        CancellationToken token)
    {
        try
        {
            await using var command = dataSource.CreateCommand($"SELECT EXISTS (SELECT 1 FROM {table})");
            return (bool)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            return false;
        }
    }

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
                await saved.ValidatePersistedAsync(reader.GetGuid(0), reader.GetFieldValue<byte[]>(1), reader.GetInt32(2), token)
                    .ConfigureAwait(false);
            }
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            // A new database has no saved connections before migrations run.
        }
    }

    private static async Task ValidateStepAsync(string operation, Func<CancellationToken, Task> validate, CancellationToken token)
    {
        try
        {
            await validate(token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
        {
            throw new ManagedSecretValidationException(operation);
        }
    }

    private static IManagedWrappingKey CreateAwsKey(string arn)
    {
#if !HONUA_EXCLUDE_AWS
        return Honua.Aws.Security.AwsKmsWrappingKey.Create(arn);
#else
        throw new InvalidOperationException("This server build does not include AWS KMS support.");
#endif
    }

    private sealed class ManagedSecretValidationException(string operation)
        : InvalidOperationException($"Managed-key startup validation could not verify {operation}. Check workload identity and use the original managed wrapping keys when restoring a database.");
}

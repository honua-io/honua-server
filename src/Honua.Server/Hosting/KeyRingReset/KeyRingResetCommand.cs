// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using System.Text.Json;
using Honua.ControlPlane;
using Honua.ControlPlane.Security;
using Honua.Core.Configuration;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.AuditLog;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;
using Honua.Infrastructure.Helpers;
using Honua.Server.Hosting.MigrateOnly;
using Honua.Server.Startup;
using Microsoft.Extensions.Logging.Console;
using Npgsql;

namespace Honua.Server.Hosting.KeyRingReset;

internal static class KeyRingResetCommand
{
    private static readonly string[] ProtectedTables =
    [
        "data_protection_keys",
        "operation_secrets",
        "configuration_document_revisions",
        "configuration_documents",
        "security_tokens",
        ExecutionJobRow.TableName,
        "workflow_runs",
        "workflow_definitions",
        "operation_proposals"
    ];

    internal sealed record Context(IConfiguration Configuration)
    {
        public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;

        public ManagedKeyRequirement KeyRequirement { get; init; } = ManagedKeyRequirement.ManagedOnly;

        public Func<ManagedKeyProviderSettings, CancellationToken, Task>? VerifyReplacementKeyAsync { get; init; }
    }

    private sealed class ResetRun
    {
        public required Context Input { get; init; }

        public required IServiceProvider Services { get; init; }

        public required KeyRingResetSummary Summary { get; init; }

        public required ILogger Logger { get; init; }
    }

    internal static async Task<int> RunFromEntryPointAsync(IConfiguration configuration, IHostEnvironment environment)
    {
        var summaryWriter = Console.Out;
        Console.SetOut(Console.Error);
        using var cancellation = new CancellationTokenSource();
        void Cancel(PosixSignalContext signalContext)
        {
            signalContext.Cancel = true;
            cancellation.Cancel();
        }

        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);

        try
        {
            var context = new Context(configuration)
            {
                KeyRequirement = environment.IsDevelopment() || environment.IsEnvironment("Test")
                    ? ManagedKeyRequirement.AllowEphemeral
                    : ManagedKeyRequirement.ManagedOnly
            };
            return await RunAsync(context, summaryWriter, cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync(
                "Key-ring reset failed before it could report: " + ex.GetType().Name + ": " + ex.Message)
                .ConfigureAwait(false);
            var summary = new KeyRingResetSummary { MetadataSchema = ResolveMetadataSchema(configuration) };
            summary.Finish(KeyRingResetOutcome.Failed, "Key-ring reset failed (" + ex.GetType().Name + ").");
            await summaryWriter.WriteLineAsync(summary.ToJson().AsMemory(), CancellationToken.None).ConfigureAwait(false);
            await summaryWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return KeyRingResetOutcome.Failed.ExitCode;
        }
        finally
        {
            Console.SetOut(summaryWriter);
        }
    }

    internal static async Task<int> RunAsync(
        Context context, TextWriter summaryWriter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(summaryWriter);

        var configuration = context.Configuration;
        var summary = new KeyRingResetSummary
        {
            MetadataSchema = ResolveMetadataSchema(configuration),
            Actor = KeyRingResetMode.ResolveActor(configuration)
        };

        await using var services = BuildServices(configuration);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Honua.KeyRingReset");

        try
        {
            await RunCoreAsync(
                new ResetRun { Input = context, Services = services, Summary = summary, Logger = logger },
                cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            summary.Finish(KeyRingResetOutcome.Cancelled, "Key-ring reset was stopped before it finished.");
        }

        await summaryWriter.WriteLineAsync(summary.ToJson().AsMemory(), CancellationToken.None).ConfigureAwait(false);
        await summaryWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        return summary.Outcome.ExitCode;
    }

    private static async Task RunCoreAsync(ResetRun run, CancellationToken cancellationToken)
    {
        var configuration = run.Input.Configuration;
        if (!ValidateRequest(run))
        {
            return;
        }

        var connectionString = await ResolveConnectionStringAsync(run, cancellationToken).ConfigureAwait(false);
        if (connectionString is null)
        {
            return;
        }

        if (!await VerifyReplacementKeyAsync(run, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var (auditKeyValid, chainKey) = await TryResolveAuditChainKeyAsync(run, cancellationToken).ConfigureAwait(false);
        if (!auditKeyValid)
        {
            return;
        }

        var schema = run.Summary.MetadataSchema;
        var stateDiscarded = false;
        try
        {
            await using var dataSource = NpgsqlDataSource.Create(connectionString);
            await DiscardProtectedStateAsync(run, dataSource, cancellationToken).ConfigureAwait(false);
            stateDiscarded = true;
            run.Summary.AuditId = await RecordAuditEventAsync(run, new AuditTarget(dataSource, connectionString), chainKey, cancellationToken).ConfigureAwait(false);
            FinishAfterDiscard(run, schema);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            KeyRingResetLog.Failed(run.Logger, schema, ex);
            if (stateDiscarded)
            {
                FinishAuditFailedAfterDiscard(run, ex);
            }
            else
            {
                run.Summary.Finish(KeyRingResetOutcome.Failed, "Key-ring reset failed (" + ex.GetType().Name + ").");
            }
        }
    }

    private static void FinishAfterDiscard(ResetRun run, string schema)
    {
        if (string.IsNullOrWhiteSpace(run.Summary.AuditId))
        {
            run.Summary.Finish(
                KeyRingResetOutcome.CompletedWithoutAudit,
                "Operation key ring and its protected state were discarded, but recording the audit event failed. Re-enter every item in reentryChecklist before serving production traffic.");
            KeyRingResetLog.Completed(run.Logger, schema, run.Summary.Actor, "unavailable");
            return;
        }

        run.Summary.Finish(KeyRingResetOutcome.Completed,
            "Operation key ring and its protected state were discarded. Re-enter every item in reentryChecklist before serving production traffic.");
        KeyRingResetLog.Completed(run.Logger, schema, run.Summary.Actor, run.Summary.AuditId);
    }

    private static void FinishAuditFailedAfterDiscard(ResetRun run, Exception ex)
        => run.Summary.Finish(
            KeyRingResetOutcome.CompletedWithoutAudit,
            "Operation key ring and its protected state were discarded, but recording the audit event failed (" + ex.GetType().Name + "). Re-enter every item in reentryChecklist before serving production traffic.");

    private static bool ValidateRequest(ResetRun run)
    {
        var refusal = FindRequestRefusal(run.Input);
        if (refusal is not null)
        {
            run.Summary.Finish(KeyRingResetOutcome.Refused, refusal);
            return false;
        }

        return true;
    }

    private static string? FindRequestRefusal(Context input)
    {
        var configuration = input.Configuration;
        if (KeyRingResetMode.Resolve(configuration) == KeyRingResetRequest.Invalid)
        {
            return $"{KeyRingResetMode.SwitchKey} must be 'true' or 'false'.";
        }

        if (MigrateOnlyMode.IsAwsLambda(input.GetEnvironmentVariable))
        {
            return $"{KeyRingResetMode.SwitchKey}=true is not supported inside AWS Lambda: run the image as a one-off container task or Job instead.";
        }

        if (!string.IsNullOrWhiteSpace(configuration[ExecutionWorkerLaunch.OperationIdVariable]))
        {
            return $"{KeyRingResetMode.SwitchKey}=true cannot be combined with an execution-worker launch.";
        }

        if (!KeyRingResetMode.IsConfirmed(configuration))
        {
            return $"Key-ring reset refused: set {KeyRingResetMode.ConfirmKey}={KeyRingResetMode.ExpectedConfirmation} to confirm discarding the operation key ring and all records it protects.";
        }

        var provider = DataProviderNames.Normalize(configuration["DataSource:Provider"]);
        return provider is DataProviderNames.Postgis or DataProviderNames.PostgreSql
            ? null
            : $"DataSource:Provider '{provider}' does not store a PostgreSQL operation key ring.";
    }

    private static async Task<string?> ResolveConnectionStringAsync(ResetRun run, CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = await ConnectionStringResolutionHelper.ResolveDefaultConnectionStringAsync(
                run.Input.Configuration,
                run.Services.GetRequiredService<IConnectionSecretResolver>(),
                cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                run.Summary.Finish(KeyRingResetOutcome.Refused, "ConnectionStrings:DefaultConnection is not configured.");
                return null;
            }

            return connectionString;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            run.Summary.Finish(KeyRingResetOutcome.Refused,
                "ConnectionStrings:DefaultConnection could not be resolved (" + ex.GetType().Name + ").");
            return null;
        }
    }

    private static async Task<bool> VerifyReplacementKeyAsync(ResetRun run, CancellationToken cancellationToken)
    {
        try
        {
            var settings = ManagedSecretStartup.ReadSettings(run.Input.Configuration, run.Input.KeyRequirement);
            if (settings.IsManaged)
            {
                var verify = run.Input.VerifyReplacementKeyAsync ?? ManagedSecretStartup.VerifyReplacementKeyRingAsync;
                await verify(settings, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            run.Summary.Finish(KeyRingResetOutcome.Refused,
                "Replacement key-ring wrapping key verification failed before any state was modified: " + ex.Message);
            return false;
        }
    }

    private static async Task<(bool Ok, ReadOnlyMemory<byte> ChainKey)> TryResolveAuditChainKeyAsync(
        ResetRun run, CancellationToken cancellationToken)
    {
        const string keyPath = AuditChainVerificationOptions.SectionName + ":Key";
        const string envPrefix = "env:";
        const string awsSecretsManagerPrefix = "aws:secretsmanager:";

        var rawKey = run.Input.Configuration[keyPath];
        var resolvedKey = rawKey;
        try
        {
            if (!string.IsNullOrWhiteSpace(rawKey))
            {
                if (rawKey.StartsWith(envPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var envName = rawKey[envPrefix.Length..].Trim();
                    resolvedKey = string.IsNullOrEmpty(envName) ? null : run.Input.GetEnvironmentVariable(envName);
                    if (string.IsNullOrWhiteSpace(resolvedKey))
                    {
                        run.Summary.Finish(KeyRingResetOutcome.Refused,
                            $"{keyPath} references environment variable '{envName}' which is not set; refused before any state was modified.");
                        return (false, default);
                    }
                }
                else if (rawKey.StartsWith(awsSecretsManagerPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    var resolver = run.Services.GetRequiredService<IConnectionSecretResolver>();
                    resolvedKey = await resolver.ResolveSecretAsync(rawKey, cancellationToken).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(resolvedKey))
                    {
                        run.Summary.Finish(KeyRingResetOutcome.Refused,
                            $"{keyPath} secret reference could not be resolved before any state was modified.");
                        return (false, default);
                    }
                }
            }

            var chainKey = new AuditChainKeySnapshot(resolvedKey).Key;
            return (true, chainKey);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            run.Summary.Finish(KeyRingResetOutcome.Refused,
                $"{keyPath} validation failed before any state was modified: {ex.Message}");
            return (false, default);
        }
    }

    private static async Task DiscardProtectedStateAsync(
        ResetRun run, NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var database = new JobStoreDatabase(dataSource, run.Summary.MetadataSchema);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var table in ProtectedTables)
        {
            var qualified = database.Table(table);
            if (!await TableExistsAsync(transaction, qualified, cancellationToken).ConfigureAwait(false))
            {
                run.Summary.DiscardedRows[table] = 0;
                continue;
            }

            await using var deleteCommand = new NpgsqlCommand($"DELETE FROM {qualified}", connection, transaction);
            var deleted = await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            run.Summary.DiscardedRows[table] = deleted;
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TableExistsAsync(
        NpgsqlTransaction transaction, string qualifiedName, CancellationToken cancellationToken)
    {
        await using var exists = new NpgsqlCommand(
            "SELECT to_regclass(@name) IS NOT NULL", transaction.Connection, transaction);
        exists.Parameters.AddWithValue("name", qualifiedName);
        return await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    private readonly record struct AuditTarget(NpgsqlDataSource DataSource, string ConnectionString);

    private static async Task<string?> RecordAuditEventAsync(
        ResetRun run, AuditTarget target, ReadOnlyMemory<byte> chainKey, CancellationToken cancellationToken)
    {
        var configuration = run.Input.Configuration;
        var logger = run.Services.GetRequiredService<ILoggerFactory>().CreateLogger<PostgresAuditLog>();
        var auditLog = new PostgresAuditLog(
            new DataSourceConnectionProvider(target.DataSource, target.ConnectionString),
            logger,
            schemaName: run.Summary.MetadataSchema,
            chainKey: chainKey);

        var details = JsonSerializer.Serialize(
            new KeyRingResetAuditDetails
            {
                MetadataSchema = run.Summary.MetadataSchema,
                Reason = KeyRingResetMode.ResolveReason(configuration),
                DiscardedRows = run.Summary.DiscardedRows
            },
            KeyRingResetJsonContext.Default.KeyRingResetAuditDetails);

        return await auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.AdminAction,
            Actor = run.Summary.Actor,
            ActorType = AuditActorType.System,
            ResourceType = "operation_key_ring",
            Action = "key_ring.reset",
            Outcome = AuditOutcome.Success,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Details = details
        }, cancellationToken).ConfigureAwait(false);
    }

    private static ServiceProvider BuildServices(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddLogging(logging =>
        {
            logging.AddConfiguration(configuration.GetSection("Logging"));
            logging.AddSimpleConsole(options => options.SingleLine = true);
            logging.Services.Configure<ConsoleLoggerOptions>(options =>
                options.LogToStandardErrorThreshold = LogLevel.Trace);
        });
        services.AddConnectionSecretResolution(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static string ResolveMetadataSchema(IConfiguration configuration)
    {
        var configured = configuration["Database:Schema"];
        return string.IsNullOrWhiteSpace(configured) ? "honua" : configured.Trim();
    }

    private sealed class DataSourceConnectionProvider(NpgsqlDataSource dataSource, string connectionString)
        : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => connectionString;

        public async Task<System.Data.Common.DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        public async Task<(System.Data.Common.DbConnection Connection, System.Data.Common.DbTransaction Transaction)> OpenTransactionAsync(
            System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();
    }
}

internal static partial class KeyRingResetLog
{
    [LoggerMessage(EventId = 9850, Level = LogLevel.Warning,
        Message = "Operation key ring reset completed for schema {Schema} by actor {Actor} (auditId={AuditId})")]
    public static partial void Completed(ILogger logger, string schema, string actor, string auditId);

    [LoggerMessage(EventId = 9851, Level = LogLevel.Error,
        Message = "Operation key ring reset failed for schema {Schema}")]
    public static partial void Failed(ILogger logger, string schema, Exception exception);
}

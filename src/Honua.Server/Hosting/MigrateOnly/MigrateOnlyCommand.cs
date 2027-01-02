// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Honua.ControlPlane.Security;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Security.Abstractions;
using Honua.ControlPlane;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Options;

namespace Honua.Server.Hosting.MigrateOnly;

internal static class MigrateOnlyCommand
{
    internal const string SummaryFormat = "honua.migrate-only/v1";

    private const string ProviderName = "postgres";

    internal sealed record Context(IConfiguration Configuration)
    {
        public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;
        public Assembly MigrationsAssembly { get; init; } = typeof(MigrateOnlyCommand).Assembly;
        public ManagedKeyRequirement KeyRequirement { get; init; } = ManagedKeyRequirement.ManagedOnly;
    }

    private sealed record MigrationRun(Context Input, IServiceProvider Services, MigrateOnlySummary Summary);

    internal static async Task<int> RunFromEntryPointAsync(IConfiguration configuration, IHostEnvironment environment)
    {
        var summaryWriter = Console.Out;
        Console.SetOut(Console.Error);
        using var cancellation = new CancellationTokenSource();
        void Cancel(PosixSignalContext context)
        {
            context.Cancel = true;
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
            await Console.Error.WriteLineAsync("Migrate-only run failed before it could report: " + ex.GetType().Name + ": " + ex.Message)
                .ConfigureAwait(false);
            var summary = new MigrateOnlySummary { MetadataSchema = ResolveMetadataSchema(configuration) };
            summary.Finish(MigrateOnlyOutcome.MigrationFailed, "Migrate-only run failed (" + ex.GetType().Name + ").");
            await summaryWriter.WriteLineAsync(summary.ToJson().AsMemory(), CancellationToken.None).ConfigureAwait(false);
            await summaryWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            return MigrateOnlyOutcome.MigrationFailed.ExitCode;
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

        var summary = new MigrateOnlySummary
        {
            MetadataSchema = ResolveMetadataSchema(configuration),
            BinarySchemaNumber = ResolveSchemaNumber(context.MigrationsAssembly),
        };

        await using var services = MigrateOnlyComposition.Build(configuration);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("Honua.MigrateOnly");
        MigrateOnlyLog.Starting(logger, summary.BinarySchemaNumber);

        try
        {
            await RunCoreAsync(new MigrationRun(context, services, summary), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            summary.Finish(MigrateOnlyOutcome.Cancelled, "The run was stopped before it finished.");
        }

        summary.BackupHooks = services.GetRequiredService<MigrateOnlyBackupHookRecorder>().Results;
        if (summary.Outcome == MigrateOnlyOutcome.Completed)
        {
            MigrateOnlyLog.Completed(logger, summary.AppliedScripts.Count, summary.SchemaNumber);
        }
        else
        {
            MigrateOnlyLog.Stopped(logger, summary.Outcome.Code, summary.Outcome.ExitCode, summary.Message ?? summary.Outcome.Code);
        }

        await summaryWriter.WriteLineAsync(summary.ToJson().AsMemory(), CancellationToken.None).ConfigureAwait(false);
        await summaryWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        return summary.Outcome.ExitCode;
    }

    private static async Task RunCoreAsync(MigrationRun run, CancellationToken cancellationToken)
    {
        var configuration = run.Input.Configuration;
        var services = run.Services;
        var summary = run.Summary;
        var migrationsAssembly = run.Input.MigrationsAssembly;
        if (MigrateOnlyMode.Resolve(configuration) == MigrateOnlyRequest.Invalid)
        {
            summary.Finish(MigrateOnlyOutcome.InvalidConfiguration,
                $"{MigrateOnlyMode.SwitchKey} must be 'true' or 'false'.");
            return;
        }

        if (MigrateOnlyMode.IsAwsLambda(run.Input.GetEnvironmentVariable))
        {
            summary.Finish(MigrateOnlyOutcome.InvalidConfiguration,
                $"{MigrateOnlyMode.SwitchKey}=true is not supported inside AWS Lambda: run the image as a container task or Job instead.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(configuration[ExecutionWorkerLaunch.OperationIdVariable]))
        {
            summary.Finish(MigrateOnlyOutcome.InvalidConfiguration,
                $"{MigrateOnlyMode.SwitchKey}=true cannot be combined with an execution-worker launch ({ExecutionWorkerLaunch.OperationIdVariable}).");
            return;
        }

        var provider = DataProviderNames.Normalize(configuration["DataSource:Provider"]);
        if (provider is not (DataProviderNames.Postgis or DataProviderNames.PostgreSql))
        {
            summary.Finish(MigrateOnlyOutcome.InvalidConfiguration,
                $"DataSource:Provider '{provider}' owns no migratable schema; migrate-only mode applies PostgreSQL migrations only.");
            return;
        }

        string? connectionString;
        try
        {
            connectionString = await ConnectionStringResolutionHelper.ResolveDefaultConnectionStringAsync(
                configuration,
                services.GetRequiredService<IConnectionSecretResolver>(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            summary.Finish(MigrateOnlyOutcome.InvalidConfiguration,
                "ConnectionStrings:DefaultConnection could not be resolved (" + ex.GetType().Name + ").");
            return;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            summary.Finish(MigrateOnlyOutcome.InvalidConfiguration, "ConnectionStrings:DefaultConnection is not configured.");
            return;
        }

        // 1. PostGIS preflight, with the same bounded retry as a fail-fast serving startup.
        var checker = services.GetRequiredService<IDatabaseCompatibilityChecker>();
        DatabaseCompatibilityResult compatibility;
        try
        {
            compatibility = await StartupDatabasePreflight.CheckWithBoundedRetryAsync(
                token => checker.CheckCompatibilityAsync(connectionString, token),
                new StartupPreflightRetry(
                    StartupDatabasePreflight.TransientRetryDelays,
                    DatabaseStartingWait(configuration),
                    static (delay, token) => Task.Delay(delay, token)),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            summary.Finish(Classify(ex, plan: null, safety: null), DescribeFailure("PostGIS preflight", ex));
            return;
        }

        if (compatibility.IsTransientFailure)
        {
            summary.Finish(MigrateOnlyOutcome.DatabaseUnavailable,
                "PostGIS preflight: " + StartupDatabasePreflight.DescribeCause(compatibility));
            return;
        }

        if (!compatibility.IsCompatible)
        {
            summary.Finish(MigrateOnlyOutcome.DatabaseIncompatible,
                compatibility.Error is DatabaseUpgradeNotSupportedException refusal
                    ? refusal.Message
                    : "PostGIS preflight failed: " + (compatibility.ErrorMessage ?? "the database is not compatible."));
            return;
        }

        if (!await ValidateManagedKeysAsync(run, connectionString, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // 2. Plan: names and classifies the pending scripts and, when they are gated, the exact
        //    approval nonce. The run below re-plans under the migration lock and is authoritative.
        var runner = services.GetRequiredService<IDatabaseMigrationRunner>();
        var safety = services.GetRequiredService<IOptions<MigrationSafetyOptions>>().Value;
        var plan = await runner.PlanMigrationsAsync(connectionString, migrationsAssembly, cancellationToken).ConfigureAwait(false);
        summary.Plan = plan;
        if (!plan.Successful)
        {
            var planError = plan.Error ?? new InvalidOperationException(plan.ErrorMessage ?? "Migration planning failed.");
            summary.Finish(Classify(planError, plan, safety), DescribeFailure("migration planning", planError, plan.ErrorMessage));
            return;
        }

        // 3. Apply through the runner, which enforces every MigrationSafety gate before any script.
        DatabaseMigrationResult result;
        try
        {
            result = await runner.RunMigrationsAsync(connectionString, migrationsAssembly, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            result = DatabaseMigrationResult.Failed(ex);
        }

        summary.AppliedScripts = result.AppliedScripts;
        if (!result.Successful)
        {
            var error = result.Error ?? new InvalidOperationException(result.ErrorMessage ?? "Database migration failed.");
            summary.Finish(Classify(error, plan, safety), DescribeFailure("migration", error, result.ErrorMessage));
            return;
        }

        // A successful run leaves no discovered script pending and has passed the runner's
        // journal/physical-schema verification, so the schema now matches this binary.
        summary.SchemaVerified = true;
        summary.SchemaNumber = summary.BinarySchemaNumber;
        summary.Finish(MigrateOnlyOutcome.Completed, null);
    }

    private static async Task<bool> ValidateManagedKeysAsync(MigrationRun run, string connectionString, CancellationToken cancellationToken)
    {
        try
        {
            var configuration = run.Input.Configuration;
            var settings = Startup.ManagedSecretStartup.ReadSettings(configuration, run.Input.KeyRequirement);
            if (settings.IsManaged)
            {
                await Startup.ManagedSecretStartup.ValidateMigrationsAsync(settings,
                    new Startup.ManagedSecretStartup.PostgreSqlTarget(connectionString, configuration["Database:Schema"],
                        run.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(Startup.ManagedSecretStartup))),
                    cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        catch (InvalidOperationException exception)
        {
            run.Summary.Finish(MigrateOnlyOutcome.InvalidConfiguration, exception.Message);
            return false;
        }
    }

    internal static MigrateOnlyOutcome Classify(Exception error, DatabaseMigrationPlan? plan, MigrationSafetyOptions? safety)
    {
        ArgumentNullException.ThrowIfNull(error);

        if (error is OperationCanceledException)
        {
            return MigrateOnlyOutcome.Cancelled;
        }

        if (error is DatabaseSchemaCompatibilityException)
        {
            return MigrateOnlyOutcome.SchemaNewerThanBinary;
        }

        if (error is DatabaseUpgradeNotSupportedException)
        {
            return MigrateOnlyOutcome.DatabaseIncompatible;
        }

        if (GatedBootShutdown.IsContractGateRefusal(error))
        {
            return MigrateOnlyOutcome.ContractApprovalRequired;
        }

        if (error is InvalidOperationException &&
            plan is { HasUnannotatedBreakingScripts: true } &&
            safety is { Enforce: true } &&
            error.Message.Contains(MigrationSafetyClassifier.CompatibilityReviewMarkerConvention, StringComparison.Ordinal))
        {
            return MigrateOnlyOutcome.UnannotatedContractMigration;
        }

        if (error is InvalidOperationException &&
            !string.IsNullOrWhiteSpace(safety?.BackupCommand) &&
            error.Message.Contains("(Database:MigrationSafety:BackupCommand)", StringComparison.Ordinal))
        {
            return MigrateOnlyOutcome.BackupFailed;
        }

        if (error is TimeoutException && error.Message.Contains("migration lock", StringComparison.Ordinal))
        {
            return MigrateOnlyOutcome.MigrationLockTimeout;
        }

        if (StartupDatabaseResilience.IsTransientConnectivityError(error))
        {
            return MigrateOnlyOutcome.DatabaseUnavailable;
        }

        return MigrateOnlyOutcome.MigrationFailed;
    }

    // Gate refusals and schema-version refusals carry operator-facing text (script names, the
    // nonce, the setting to change) and no connection details, so they are reported verbatim.
    // Anything else is reduced to its failure class: provider messages can name hosts.
    private static string DescribeFailure(string phase, Exception error, string? runnerMessage = null)
    {
        if (GatedBootShutdown.IsSchemaCompatibilityRefusal(error) ||
            GatedBootShutdown.IsContractGateRefusal(error) ||
            (error is InvalidOperationException && error.Message.Contains("Database:MigrationSafety", StringComparison.Ordinal)) ||
            (error is TimeoutException && error.Message.Contains("migration lock", StringComparison.Ordinal)))
        {
            return error.Message;
        }

        if (StartupDatabaseResilience.IsTransientConnectivityError(error))
        {
            return phase + ": " + StartupDatabaseResilience.DescribeFailureClass(error);
        }

        return phase + " failed (" + error.GetType().Name + ")" +
            (string.IsNullOrWhiteSpace(runnerMessage) || runnerMessage == error.Message ? "." : ": " + runnerMessage);
    }

    private static TimeSpan DatabaseStartingWait(IConfiguration configuration)
        => (configuration.GetSection(StartupResilienceOptions.SectionName).Get<StartupResilienceOptions>()
            ?? new StartupResilienceOptions()).DatabaseStartingWait;

    private static string ResolveMetadataSchema(IConfiguration configuration)
    {
        var configured = configuration["Database:Schema"];
        return string.IsNullOrWhiteSpace(configured) ? "honua" : configured.Trim();
    }

    internal static int? ResolveSchemaNumber(Assembly migrationsAssembly)
    {
        int? highest = null;
        foreach (var resource in migrationsAssembly.GetManifestResourceNames())
        {
            if (!resource.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var withoutExtension = resource[..^4];
            var scriptName = withoutExtension[(withoutExtension.LastIndexOf('.') + 1)..];
            var digits = 0;
            while (digits < scriptName.Length && char.IsAsciiDigit(scriptName[digits]))
            {
                digits++;
            }

            if (digits > 0 &&
                int.TryParse(scriptName.AsSpan(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                (highest is null || number > highest))
            {
                highest = number;
            }
        }

        return highest;
    }

    private sealed class MigrateOnlySummary
    {
        public MigrateOnlyOutcome Outcome { get; private set; } = MigrateOnlyOutcome.MigrationFailed;

        public string? Message { get; private set; }

        public required string MetadataSchema { get; init; }

        public int? BinarySchemaNumber { get; init; }

        public int? SchemaNumber { get; set; }

        public bool SchemaVerified { get; set; }

        public DatabaseMigrationPlan? Plan { get; set; }

        public IReadOnlyList<string> AppliedScripts { get; set; } = Array.Empty<string>();

        public IReadOnlyList<DatabaseMigrationBackupHookResult> BackupHooks { get; set; } = Array.Empty<DatabaseMigrationBackupHookResult>();

        public void Finish(MigrateOnlyOutcome outcome, string? message)
        {
            Outcome = outcome;
            Message = message;
        }

        public string ToJson()
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("format", SummaryFormat);
                writer.WriteString("outcome", Outcome.Outcome);
                writer.WriteString("code", Outcome.Code);
                writer.WriteNumber("exitCode", Outcome.ExitCode);
                if (Message is not null)
                {
                    writer.WriteString("message", Message);
                }

                writer.WriteString("provider", ProviderName);
                writer.WriteString("metadataSchema", MetadataSchema);
                WriteNullableNumber(writer, "binarySchemaNumber", BinarySchemaNumber);
                WriteNullableNumber(writer, "schemaNumber", SchemaNumber);
                writer.WriteBoolean("schemaVerified", SchemaVerified);
                if (Plan is { Successful: true } plan)
                {
                    writer.WriteBoolean("journalWasEmpty", !plan.JournalIsNonEmpty);
                }

                writer.WriteStartArray("appliedScripts");
                foreach (var script in AppliedScripts)
                {
                    writer.WriteStringValue(script);
                }

                writer.WriteEndArray();

                writer.WriteStartArray("pendingScripts");
                if (Plan is { Successful: true } planned)
                {
                    var classifications = planned.PendingScriptClassifications
                        .ToDictionary(classification => classification.ScriptName, StringComparer.Ordinal);
                    foreach (var script in planned.PendingScripts)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("script", script);
                        writer.WriteString("classification", classifications.TryGetValue(script, out var classification)
                            ? FormatClassification(classification.Classification)
                            : "unclassified");
                        writer.WriteEndObject();
                    }
                }

                writer.WriteEndArray();

                if (Outcome == MigrateOnlyOutcome.ContractApprovalRequired && Plan?.ContractApprovalNonce is { } nonce)
                {
                    writer.WriteStartObject("contractApproval");
                    writer.WriteString("setting", MigrationSafetyOptions.ApproveContractMigrationsKey);
                    writer.WriteString("nonce", nonce);
                    writer.WriteEndObject();
                }

                writer.WriteStartArray("backupHooks");
                foreach (var hook in BackupHooks)
                {
                    writer.WriteStartObject();
                    writer.WriteString("outcome", hook.Outcome);
                    writer.WriteBoolean("succeeded", hook.Succeeded);
                    WriteNullableNumber(writer, "exitCode", hook.ExitCode);
                    writer.WriteNumber("durationMilliseconds", hook.DurationMilliseconds);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        private static void WriteNullableNumber(Utf8JsonWriter writer, string name, int? value)
        {
            if (value is { } number)
            {
                writer.WriteNumber(name, number);
            }
            else
            {
                writer.WriteNull(name);
            }
        }

        private static string FormatClassification(MigrationSafetyClassification classification) => classification switch
        {
            MigrationSafetyClassification.Expand => "expand",
            MigrationSafetyClassification.ContractAnnotated => "contract-annotated",
            MigrationSafetyClassification.ContractUnannotated => "contract-unannotated",
            _ => "unclassified",
        };
    }
}

internal static partial class MigrateOnlyLog
{
    [LoggerMessage(EventId = 6470, Level = LogLevel.Information,
        Message = "Migrate-only run starting; this binary's schema number is {BinarySchemaNumber}. No HTTP listener or background service is started.")]
    public static partial void Starting(ILogger logger, int? binarySchemaNumber);

    [LoggerMessage(EventId = 6471, Level = LogLevel.Information,
        Message = "Migrate-only run completed: applied {AppliedCount} script(s); schema number {SchemaNumber}.")]
    public static partial void Completed(ILogger logger, int appliedCount, int? schemaNumber);

    [LoggerMessage(EventId = 6472, Level = LogLevel.Error,
        Message = "Migrate-only run stopped ({Code}, exit {ExitCode}): {Reason}")]
    public static partial void Stopped(ILogger logger, string code, int exitCode, string reason);
}

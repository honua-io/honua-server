// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Core.Configuration;
using Microsoft.Extensions.Options;

namespace Honua.Infrastructure.Monitoring;

internal interface IDeployPreflightProbe
{
    // Probes with a freshly read migration plan (deploy decisions).
    Task<DeployPreflightSnapshot> ProbeAsync(CancellationToken cancellationToken = default);

    // Probes, reusing a migration plan read within maxMigrationPlanAge. For
    // periodic evaluators, which would otherwise scan every migration journal on each pass.
    Task<DeployPreflightSnapshot> ProbeAsync(TimeSpan maxMigrationPlanAge, CancellationToken cancellationToken = default);
}

internal sealed class DeployPreflightProbe(
    IConfiguration configuration,
    IReadinessCheckService readinessCheckService,
    IDatabaseMigrationRunner migrationRunner,
    MigrationState migrationState,
    DatabaseCompatibilityState databaseCompatibilityState,
    ILogger<DeployPreflightProbe> logger,
    IConnectionSecretResolver? secretResolver = null,
    IOptions<MigrationSafetyOptions>? migrationSafetyOptions = null,
    MigrationBackupHookState? backupHookState = null,
    DatabaseSessionSettingsState? sessionSettingsState = null,
    DeployPreflightMigrationPlanCache? migrationPlanCache = null) : IDeployPreflightProbe
{
    private const string MigrationPlanUnavailableMessage = "Migration planning is temporarily unavailable.";

    // How stale a migration plan periodic evaluators accept.
    internal static readonly TimeSpan BackgroundMigrationPlanMaxAge = TimeSpan.FromMinutes(5);

    public Task<DeployPreflightSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
        => ProbeAsync(TimeSpan.Zero, cancellationToken);

    public async Task<DeployPreflightSnapshot> ProbeAsync(TimeSpan maxMigrationPlanAge, CancellationToken cancellationToken = default)
    {
        var readiness = await readinessCheckService.CheckReadinessAsync(cancellationToken).ConfigureAwait(false);
        var migration = await BuildMigrationSnapshotAsync(maxMigrationPlanAge, cancellationToken).ConfigureAwait(false);
        var compatibilitySnapshot = BuildDatabaseCompatibilitySnapshot();

        // null = check not applicable (no connection string); treat as compatible
        var databaseCompatible = compatibilitySnapshot is null || compatibilitySnapshot.IsCompatible;

        var readyForCoordinatedDeploy = readiness.IsReady &&
            migration.PlanAvailable &&
            !migration.UpgradeRequired &&
            !migration.HasPendingContractScripts &&
            databaseCompatible;

        return new DeployPreflightSnapshot
        {
            Status = readyForCoordinatedDeploy ? "ready" : "blocked",
            ReadyForCoordinatedDeploy = readyForCoordinatedDeploy,
            Message = BuildPreflightMessage(readiness, migration, compatibilitySnapshot),
            Readiness = new DeployPreflightReadinessSnapshot
            {
                IsReady = readiness.IsReady,
                StatusCode = readiness.StatusCode,
                Message = readiness.Message
            },
            Migration = migration,
            DatabaseCompatibility = compatibilitySnapshot,
            // Advisory only: a role-defaults mismatch is logged and surfaced, never blocking.
            DatabaseSessionSettings = sessionSettingsState?.Snapshot
        };
    }

    private async Task<DeployPreflightMigrationSnapshot> BuildMigrationSnapshotAsync(
        TimeSpan maxMigrationPlanAge,
        CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = await ConnectionStringResolutionHelper.ResolveDefaultConnectionStringAsync(
                configuration,
                secretResolver,
                cancellationToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return new DeployPreflightMigrationSnapshot
                {
                    LifecycleStatus = GetMigrationStatusLabel(migrationState.Status),
                    Message = GetMigrationStatusMessage(migrationState),
                    PlanAvailable = false,
                    UpgradeRequired = false,
                    PlanError = "No database connection string configured."
                };
            }

            DatabaseMigrationPlan plan = await PlanMigrationsAsync(
                connectionString,
                maxMigrationPlanAge,
                cancellationToken).ConfigureAwait(false);
            if (!plan.Successful)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DeployPreflightProbeLog.MigrationPlanUnsuccessful(logger, plan.ErrorMessage ?? "unspecified", plan.Error);
            }
            var backupHook = plan.Successful
                ? MigrationBackupHookStatusMapper.Build(
                    plan,
                    migrationSafetyOptions?.Value ?? new MigrationSafetyOptions(),
                    backupHookState?.Latest)
                : null;

            return new DeployPreflightMigrationSnapshot
            {
                LifecycleStatus = GetMigrationStatusLabel(migrationState.Status),
                Message = GetMigrationStatusMessage(migrationState),
                PlanAvailable = plan.Successful,
                UpgradeRequired = plan.Successful && plan.UpgradeRequired,
                HasPendingContractScripts = plan.Successful && plan.HasContractScripts,
                HasUnannotatedContractScripts = plan.Successful && plan.HasUnannotatedBreakingScripts,
                PendingScripts = plan.PendingScripts,
                PendingContractScripts = plan.ContractScriptNames,
                PendingScriptClassifications = plan.PendingScriptClassifications,
                ScriptBindings = plan.ScriptBindings,
                ContractApprovalNonce = plan.ContractApprovalNonce,
                ExecutedButNotDiscoveredScripts = plan.ExecutedButNotDiscoveredScripts,
                PlanError = plan.Successful ? null : MigrationPlanUnavailableMessage,
                BackupHook = backupHook
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Intentional broad catch: migration planning failure must not fail the whole
            // preflight probe. The client only sees the generic degraded message; log the
            // underlying failure so operators can diagnose why coordinated deploys are blocked.
            DeployPreflightProbeLog.MigrationPlanningFailed(logger, ex);

            return new DeployPreflightMigrationSnapshot
            {
                LifecycleStatus = GetMigrationStatusLabel(migrationState.Status),
                Message = GetMigrationStatusMessage(migrationState),
                PlanAvailable = false,
                UpgradeRequired = false,
                PlanError = "Migration planning is temporarily unavailable."
            };
        }
    }

    private async Task<DatabaseMigrationPlan> PlanMigrationsAsync(
        string connectionString,
        TimeSpan maxMigrationPlanAge,
        CancellationToken cancellationToken)
    {
        // Read before planning: a migration that finishes while this plan is read leaves the
        // stored entry one transition behind, so the next caller reads again.
        var transitions = migrationState.Transitions;
        if (maxMigrationPlanAge > TimeSpan.Zero
            && migrationPlanCache?.TryGet(connectionString, transitions, maxMigrationPlanAge) is { } cached)
        {
            return cached;
        }

        var plan = await migrationRunner.PlanMigrationsAsync(
            connectionString,
            typeof(Program).Assembly,
            cancellationToken).ConfigureAwait(false);
        migrationPlanCache?.Store(connectionString, transitions, plan);
        return plan;
    }

    private static string BuildPreflightMessage(
        ReadinessResult readiness,
        DeployPreflightMigrationSnapshot migration,
        DeployPreflightDatabaseCompatibilitySnapshot? compatibility)
    {
        if (!readiness.IsReady)
        {
            return readiness.Message;
        }

        if (!migration.PlanAvailable)
        {
            return migration.PlanError ?? "Migration planning is unavailable for this instance.";
        }

        if (migration.HasPendingContractScripts)
        {
            return "Pending contract-phase (backward-incompatible) migrations must run in a dedicated "
                + "contract step, not alongside a rolling deployment.";
        }

        if (migration.UpgradeRequired)
        {
            return "Pending migrations must be reconciled before coordinated deployment.";
        }

        if (compatibility is not null && !compatibility.IsCompatible)
        {
            return compatibility.ErrorMessage ?? "Database compatibility check failed.";
        }

        return "Instance is ready for coordinated deployment.";
    }

    internal static string GetMigrationStatusLabel(MigrationLifecycleStatus status) =>
        status switch
        {
            MigrationLifecycleStatus.Running => "running",
            MigrationLifecycleStatus.Succeeded => "succeeded",
            MigrationLifecycleStatus.Skipped => "skipped",
            MigrationLifecycleStatus.Failed => "failed",
            _ => "unknown"
        };

    internal static string? GetMigrationStatusMessage(MigrationState migrationState)
    {
        if (!string.IsNullOrWhiteSpace(migrationState.StatusMessage))
        {
            return migrationState.StatusMessage;
        }

        return migrationState.Status switch
        {
            MigrationLifecycleStatus.Running => "Database migrations in progress.",
            MigrationLifecycleStatus.Failed => "Database migrations failed.",
            MigrationLifecycleStatus.Unknown => "Database migrations not completed.",
            _ => null
        };
    }

    private DeployPreflightDatabaseCompatibilitySnapshot? BuildDatabaseCompatibilitySnapshot()
    {
        var result = databaseCompatibilityState.Result;
        if (result is null)
        {
            return null;
        }

        return new DeployPreflightDatabaseCompatibilitySnapshot
        {
            IsCompatible = result.IsCompatible,
            EngineVersion = result.EngineVersion,
            PostGisVersion = result.PostGisVersion,
            PostGisRasterVersion = result.PostGisRasterVersion,
            InstalledExtensions = result.InstalledExtensions,
            Warnings = result.Warnings,
            ErrorMessage = result.ErrorMessage
        };
    }
}

internal static partial class DeployPreflightProbeLog
{
    [LoggerMessage(
        EventId = 7405,
        Level = LogLevel.Warning,
        Message = "Deploy preflight migration planning failed; reporting degraded migration snapshot")]
    public static partial void MigrationPlanningFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Deploy preflight migration planning returned unsuccessful plan: {PlanError}")]
    public static partial void MigrationPlanUnsuccessful(ILogger logger, string planError, Exception? exception = null);
}

internal sealed class DeployPreflightSnapshot
{
    public required string Status { get; init; }

    public required bool ReadyForCoordinatedDeploy { get; init; }

    public required string Message { get; init; }

    public required DeployPreflightReadinessSnapshot Readiness { get; init; }

    public required DeployPreflightMigrationSnapshot Migration { get; init; }

    public DeployPreflightDatabaseCompatibilitySnapshot? DatabaseCompatibility { get; init; }

    public DatabaseSessionSettingsSnapshot? DatabaseSessionSettings { get; init; }
}

internal sealed class DeployPreflightReadinessSnapshot
{
    public required bool IsReady { get; init; }

    public required int StatusCode { get; init; }

    public required string Message { get; init; }
}

internal sealed class DeployPreflightMigrationSnapshot
{
    public required string LifecycleStatus { get; init; }

    public string? Message { get; init; }

    public bool PlanAvailable { get; init; }

    public bool UpgradeRequired { get; init; }

    // A pending contract-phase script blocks coordinated-deploy readiness, because that change must not ride a rolling deploy.
    public bool HasPendingContractScripts { get; init; }

    public bool HasUnannotatedContractScripts { get; init; }

    public IReadOnlyList<string> PendingScripts { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> PendingContractScripts { get; init; } = Array.Empty<string>();

    public IReadOnlyList<MigrationScriptClassification> PendingScriptClassifications { get; init; }
        = Array.Empty<MigrationScriptClassification>();

    public IReadOnlyList<DatabaseMigrationScriptBinding> ScriptBindings { get; init; }
        = Array.Empty<DatabaseMigrationScriptBinding>();

    public string? ContractApprovalNonce { get; init; }

    public IReadOnlyList<string> ExecutedButNotDiscoveredScripts { get; init; } = Array.Empty<string>();

    public string? PlanError { get; init; }

    public MigrationBackupHookStatus? BackupHook { get; init; }
}

internal sealed class DeployPreflightDatabaseCompatibilitySnapshot
{
    public required bool IsCompatible { get; init; }

    public required string EngineVersion { get; init; }

    public string? PostGisVersion { get; init; }

    public string? PostGisRasterVersion { get; init; }

    public IReadOnlyList<string> InstalledExtensions { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public string? ErrorMessage { get; init; }
}

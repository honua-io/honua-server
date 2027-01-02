// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using DbUp;
using DbUp.Engine;
using DbUp.Engine.Output;
using DbUp.Engine.Transactions;
using DbUp.Postgresql;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Honua.Db.Postgres.Features.Attachments;
using DbUp.ScriptProviders;
using Honua.Db.Postgres.Features.Raster;

namespace Honua.Db.Postgres.Features.Infrastructure.Migrations;

internal sealed partial class PostgresDatabaseMigrationRunner : IDatabaseMigrationRunner
{
    internal const long MigrationLockKey = 8_044_282_257_919_950_151;
    private const string SafeMigrationFailureMessage =
        "Database migration planning failed; reconcile the migration journal and schema before retrying.";
    private const string BackupHookSucceededOutcome = "succeeded";
    private const string BackupHookFailedOutcome = "failed";
    private const int BackupHookStderrMaxLength = 500;

    internal const string AdoptSeededSchemaOnFirstMigrationKey = "Database:AdoptSeededSchemaOnFirstMigration";
    internal static readonly TimeSpan DefaultMigrationLockTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan DefaultMigrationExecutionTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MigrationUnlockTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _migrationLockWaitTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _backupCommandTimeout = TimeSpan.FromHours(1);
    private static readonly IComparer<string> _migrationScriptNameComparer = new MigrationScriptNameComparer();
    private static readonly IReadOnlySet<string> _noReaderVerifiedMigrations = new HashSet<string>(StringComparer.Ordinal);

    internal const string ReaderCompatibilityTable = PostgresReaderCompatibilityJournal.Table;

    private readonly MigrationSafetyOptions _safetyOptions;
    private readonly IDatabaseMigrationBackupHookRecorder? _backupHookRecorder;
    private readonly string? _contractApprovalToken;
    private readonly string _metadataSchemaVariable;
    private readonly string _metadataSchema;
    private readonly bool _includeConfiguredSchemaAdoption;
    private readonly bool _adoptSeededSchemaOnFirstMigration;
    private readonly IDatabaseSchemaGuard _schemaGuard;
    private readonly PostgresCoreSchemaMigrationManifest _migrations;
    private readonly ILogger _logger;

    public PostgresDatabaseMigrationRunner(
        IDatabaseSchemaGuard schemaGuard,
        PostgresCoreSchemaMigrationManifest migrations,
        IOptions<MigrationSafetyOptions>? safetyOptions = null,
        IConfiguration? configuration = null,
        IDatabaseMigrationBackupHookRecorder? backupHookRecorder = null,
        ILogger<PostgresDatabaseMigrationRunner>? logger = null)
    {
        _schemaGuard = schemaGuard ?? throw new ArgumentNullException(nameof(schemaGuard));
        _migrations = migrations ?? throw new ArgumentNullException(nameof(migrations));
        _safetyOptions = safetyOptions?.Value ?? new MigrationSafetyOptions();
        _backupHookRecorder = backupHookRecorder;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        var configuredMetadataSchema = configuration?["Database:Schema"];
        var metadataSchema = string.IsNullOrWhiteSpace(configuredMetadataSchema)
            ? PostgresSchemaConfiguration.DefaultMetadataSchema
            : configuredMetadataSchema.Trim();
        _metadataSchemaVariable = SchemaSearchPath.ValidateAndQuote(metadataSchema);
        _metadataSchema = metadataSchema;
        _includeConfiguredSchemaAdoption = !string.Equals(
            metadataSchema,
            PostgresSchemaConfiguration.DefaultMetadataSchema,
            StringComparison.Ordinal);

        _adoptSeededSchemaOnFirstMigration =
            bool.TryParse(configuration?[AdoptSeededSchemaOnFirstMigrationKey], out var adoptSeededSchema) && adoptSeededSchema;

        // The contract-apply approval is an explicit top-level operator signal
        // (HONUA_APPROVE_CONTRACT_MIGRATIONS=<nonce>), read via the IConfiguration indexer (Abstractions
        // only, no Binder dependency). It intentionally lives outside the bound options record so an
        // operator can grant one-shot approval for a single upgrade without editing config files. The raw
        // token is validated against the pending-script nonce at apply time, so a stale value can
        // never approve a later, unrelated contract migration.
        var rawApproval = configuration?[MigrationSafetyOptions.ApproveContractMigrationsKey];
        _contractApprovalToken = string.IsNullOrWhiteSpace(rawApproval) ? null : rawApproval.Trim();
    }

    public async Task<DatabaseMigrationPlan> PlanMigrationsAsync(
        string connectionString,
        Assembly migrationsAssembly,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ValidateArguments(connectionString, migrationsAssembly);
            cancellationToken.ThrowIfCancellationRequested();

            var usesCanonicalMigrationRoots = UsesCanonicalMigrationRoots(migrationsAssembly);
            await using var connection = usesCanonicalMigrationRoots ? new NpgsqlConnection(connectionString) : null;
            if (connection is not null)
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await VerifyUpgradeFloorAsync(connection, cancellationToken).ConfigureAwait(false);
            }

            var context = await ResolveMigrationContextAsync(connection, cancellationToken).ConfigureAwait(false);
            var upgrader = CreateUpgrader(BuildMigrationConnectionString(connectionString), migrationsAssembly, context);
            var journalIsNonEmpty = JournalIsNonEmpty(upgrader);
            var readerVerified = await VerifyReaderCompatibilityAsync(
                upgrader, migrationsAssembly, usesCanonicalMigrationRoots, connection,
                BuildMigrationConnectionString(connectionString), cancellationToken).ConfigureAwait(false);
            if (connection is not null)
            {
                await VerifyPreMigrationConsistencyAsync(connection, journalIsNonEmpty, readerVerified, cancellationToken)
                    .ConfigureAwait(false);
            }

            var scripts = upgrader.GetScriptsToExecute();
            if (TryBuildSkippedReleaseRejection(scripts, upgrader.GetExecutedScripts()) is { } skippedRelease)
            {
                return DatabaseMigrationPlan.Failed(skippedRelease, skippedRelease.Message);
            }

            var pendingScripts = scripts.Select(script => script.Name).ToArray();
            var classifications = ClassifyScripts(scripts);
            var executedButNotDiscoveredScripts = upgrader.GetExecutedButNotDiscoveredScripts().ToArray();
            var bindings = context.AttachmentSchema is null ? Array.Empty<DatabaseMigrationScriptBinding>() :
                AttachmentSchemaScriptProvider.Describe(migrationsAssembly, _metadataSchema, context.AttachmentSchema, _migrations.Attachments!);

            return DatabaseMigrationPlan.Succeeded(
                pendingScripts,
                executedButNotDiscoveredScripts,
                classifications,
                journalIsNonEmpty) with
            {
                ScriptBindings = bindings,
                ContractApprovalNonce = ComputeApprovalNonce(classifications, bindings)
            };
        }
        catch (Exception ex) when (ex is DatabaseSchemaCompatibilityException or DatabaseUpgradeNotSupportedException)
        {
            return DatabaseMigrationPlan.Failed(ex, ex.Message);
        }
        // Intentionally broad: map any planning failure (bad connection string, DbUp/journal errors,
        // etc.) to the typed DatabaseMigrationPlan.Failed result with a sanitized message; the raw
        // exception is carried on the result for the caller to log without leaking it to end users.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return DatabaseMigrationPlan.Failed(ex, SafeMigrationFailureMessage);
        }
    }

    private static MigrationScriptClassification[] ClassifyScripts(IEnumerable<SqlScript> scripts)
        => scripts
            .Select(script => MigrationSafetyClassifier.Classify(script.Name, script.Contents))
            .ToArray();

    private InvalidOperationException? TryBuildSafetyRejection(
        IReadOnlyList<MigrationScriptClassification> classifications)
    {
        if (!_safetyOptions.Enforce)
        {
            return null;
        }

        var unannotated = classifications
            .Where(c => c.Classification == MigrationSafetyClassification.ContractUnannotated)
            .ToArray();

        if (unannotated.Length == 0)
        {
            return null;
        }

        var details = unannotated.Select(
            classification =>
                $"{classification.ScriptName} [{string.Join(", ", classification.BreakingRules)}]");

        return new InvalidOperationException(
            "Refusing to apply potentially backward-incompatible (contract-phase) migration(s) that are " +
            $"not declared rollout-safe: {string.Join(", ", details)}. Each must carry the marker " +
            $"'{MigrationSafetyClassifier.CompatibilityReviewMarkerConvention}' so its expand/contract " +
            "safety is reviewed, or set 'Database:MigrationSafety:Enforce=false' to override.");
    }

    private InvalidOperationException? TryBuildSkippedReleaseRejection(
        IEnumerable<SqlScript> pendingScripts, IEnumerable<string> executedScripts)
    {
        if (!_safetyOptions.Enforce)
        {
            return null;
        }

        var steps = MigrationContractStep.FindStepsPendingWithTheirExpand(
            pendingScripts.ToDictionary(script => script.Name, script => script.Contents, StringComparer.Ordinal),
            executedScripts);
        return steps.Count == 0
            ? null
            : new InvalidOperationException(
                "Refusing to add a replacement and remove what it replaces in one upgrade, because the running release could " +
                $"not be restored without a database backup: {string.Join(", ", steps)}. Upgrade to the release before this one " +
                "first and confirm it is healthy, or take a verified backup and set 'Database:MigrationSafety:Enforce=false'.");
    }

    private InvalidOperationException? TryBuildContractGateRejection(
        IReadOnlyList<MigrationScriptClassification> classifications,
        bool journalIsNonEmpty,
        IReadOnlyList<DatabaseMigrationScriptBinding> bindings)
    {
        if (_safetyOptions.ContractApplyPolicy != ContractApplyPolicy.Gate)
        {
            return null;
        }

        // Fresh installs (empty journal) always provision fully — quickstart stays zero-config and the
        // annotated baseline scripts are never gated.
        if (!journalIsNonEmpty)
        {
            return null;
        }

        var pendingAnnotated = classifications
            .Where(c => c.Classification == MigrationSafetyClassification.ContractAnnotated)
            .Select(c => c.ScriptName)
            .ToArray();

        if (pendingAnnotated.Length == 0)
        {
            return null;
        }

        // One-shot nonce: the approval token must match the digest of THIS pending contract-script
        // set. A blanket/stale value (e.g. a left-behind "true") never matches, so approving one upgrade
        // does not silently approve the next one.
        var expectedNonce = ComputeApprovalNonce(classifications, bindings);
        if (_contractApprovalToken != null &&
            string.Equals(_contractApprovalToken, expectedNonce, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new InvalidOperationException(
            "Migration safety gate blocked pending contract-phase migration(s) on an existing database: " +
            $"{string.Join(", ", pendingAnnotated)}. These reviewed (annotated) contract migrations narrow " +
            "or drop schema and must not ride along an unattended upgrade while older nodes are still " +
            "serving (Database:MigrationSafety:ContractApplyPolicy=Gate). Review them first via " +
            "'GET /api/v1/admin/deploy/preflight' and 'GET /api/v1/admin/observability/migrations', then set " +
            $"'{MigrationSafetyOptions.ApproveContractMigrationsKey}={expectedNonce}' to apply them (a one-shot " +
            "token bound to these exact scripts that will not approve any later contract migration). To apply " +
            "them out of band, run the target image once with HONUA_MIGRATE_ONLY=true and the same approval " +
            "before the serving replicas start with HONUA_SKIP_MIGRATIONS=true; migrate-only applies the same gates.");
    }

    internal static string? ComputeApprovalNonce(
        IReadOnlyList<MigrationScriptClassification> classifications,
        IReadOnlyList<DatabaseMigrationScriptBinding> bindings)
    {
        var pending = classifications
            .Where(c => c.Classification == MigrationSafetyClassification.ContractAnnotated)
            .Select(c => c.ScriptName).ToArray();
        if (pending.Length == 0)
        {
            return null;
        }

        // Existing default-schema and synthetic approvals retain their established
        // identity. A custom attachment projection additionally binds the reviewed
        // physical authority and exact resource/rendering bytes.
        var custom = bindings.Where(binding => binding.ConfiguredSchema != "honua")
            .OrderBy(binding => binding.ScriptName, StringComparer.Ordinal).ToArray();
        var bindingContext = string.Join("\n", custom.Select(binding => string.Join("\n",
            binding.ScriptName, binding.ConfiguredSchema, binding.PhysicalSchema,
            binding.AttachmentsTable, binding.ImportCleanupTable,
            binding.ResourceSha256, binding.RenderedSqlSha256) +
            (binding.PreambleResourceName is null && binding.PreambleResourceSha256 is null
                ? string.Empty
                : string.Join("\n", string.Empty, binding.PreambleResourceName, binding.PreambleResourceSha256))));
        return custom.Length == 0
            ? MigrationSafetyClassifier.ComputeContractApprovalNonce(pending)
            : MigrationSafetyClassifier.ComputeContractApprovalNonce(pending.Concat(
                ["attachment-binding:" + AttachmentSchemaScriptProvider.SqlDigest(bindingContext)]));
    }

    private static bool JournalIsNonEmpty(UpgradeEngine upgrader)
        => upgrader.GetExecutedScripts().Count > 0;

    private Task VerifyPreMigrationConsistencyAsync(
        NpgsqlConnection connection,
        bool journalIsNonEmpty,
        IReadOnlySet<string> readerVerified,
        CancellationToken cancellationToken)
        => _adoptSeededSchemaOnFirstMigration && !journalIsNonEmpty
            ? _schemaGuard.VerifyFirstMigrationAdoptionAsync(connection, cancellationToken)
            : readerVerified.Count == 0
                ? _schemaGuard.VerifyConsistencyAsync(connection, cancellationToken)
                : _schemaGuard.VerifyConsistencyAsync(connection, readerVerified, cancellationToken);

    private Task VerifyUpgradeFloorAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
        => _migrations.UpgradeFloor?.VerifyAsync(connection, cancellationToken) ?? Task.CompletedTask;

    private static string CreateMigrationRunId()
        => "schema-migration-" + Guid.NewGuid().ToString("N");

    internal TimeSpan LockWaitTimeout { get; init; } = _migrationLockWaitTimeout;

    internal MigrationRetryPolicy RetryPolicy { get; init; } = MigrationRetryPolicy.Default;

    public async Task<DatabaseMigrationResult> RunMigrationsAsync(
        string connectionString,
        Assembly migrationsAssembly,
        CancellationToken cancellationToken = default)
    {
        ValidateArguments(connectionString, migrationsAssembly);
        cancellationToken.ThrowIfCancellationRequested();

        var migrationConnectionString = BuildMigrationConnectionString(connectionString);
        return await PostgresMigrationTransientRetry.ExecuteAsync(
            ct => RunMigrationsAttemptAsync(migrationConnectionString, migrationsAssembly, ct),
            RetryPolicy.Logger is null ? RetryPolicy with { Logger = _logger } : RetryPolicy,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<DatabaseMigrationResult> RunMigrationsAttemptAsync(
        string migrationConnectionString,
        Assembly migrationsAssembly,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var advisoryLock = await PostgresMigrationAdvisoryLock.AcquireAsync(
                migrationConnectionString,
                LockWaitTimeout,
                cancellationToken).ConfigureAwait(false);
            var lockConnection = advisoryLock.Connection;
            try
            {
                var usesCanonicalMigrationRoots = UsesCanonicalMigrationRoots(migrationsAssembly);
                if (usesCanonicalMigrationRoots)
                {
                    await VerifyUpgradeFloorAsync(lockConnection, cancellationToken).ConfigureAwait(false);
                }

                var context = await ResolveMigrationContextAsync(
                    usesCanonicalMigrationRoots ? lockConnection : null,
                    cancellationToken).ConfigureAwait(false);
                UpgradeEngine CreateCurrentUpgrader() => CreateUpgrader(migrationConnectionString, migrationsAssembly, context);
                var upgrader = CreateCurrentUpgrader();
                var journalIsNonEmpty = JournalIsNonEmpty(upgrader);
                var readerVerified = await VerifyReaderCompatibilityAsync(
                    upgrader, migrationsAssembly, usesCanonicalMigrationRoots, lockConnection,
                    migrationConnectionString, cancellationToken).ConfigureAwait(false);
                if (usesCanonicalMigrationRoots)
                {
                    await VerifyPreMigrationConsistencyAsync(lockConnection, journalIsNonEmpty, readerVerified, cancellationToken)
                        .ConfigureAwait(false);
                }

                var pendingScripts = upgrader.GetScriptsToExecute();
                var classifications = ClassifyScripts(pendingScripts);
                var bindings = context.AttachmentSchema is null ? Array.Empty<DatabaseMigrationScriptBinding>() :
                    AttachmentSchemaScriptProvider.Describe(migrationsAssembly, _metadataSchema, context.AttachmentSchema, _migrations.Attachments!);
                var migrationRunId = CreateMigrationRunId();

                // 1. ADR-0060 fail-closed: reject unannotated contract scripts (default Enforce=true).
                if (TryBuildSafetyRejection(classifications) is { } rejection)
                {
                    return DatabaseMigrationResult.Failed(rejection, rejection.Message);
                }

                if (TryBuildSkippedReleaseRejection(pendingScripts, upgrader.GetExecutedScripts()) is { } skippedRelease)
                {
                    return DatabaseMigrationResult.Failed(skippedRelease, skippedRelease.Message);
                }

                // 2. Journal-scoped contract-apply gate: block annotated contract scripts on an
                //    existing database unless the operator approved them.
                if (TryBuildContractGateRejection(classifications, journalIsNonEmpty, bindings) is { } gateRejection)
                {
                    return DatabaseMigrationResult.Failed(gateRejection, gateRejection.Message);
                }

                // 3. Optional pre-migration backup hook: runs only when contract-class scripts are pending
                //    on an existing database, immediately before they are applied. A hook failure fails the
                //    run closed (nothing is applied).
                if (await TryRunBackupHookAsync(classifications, journalIsNonEmpty, migrationRunId, cancellationToken)
                        .ConfigureAwait(false) is { } backupFailure)
                {
                    return DatabaseMigrationResult.Failed(backupFailure, backupFailure.Message);
                }

                // A backup hook can take time or execute operator-owned work. Re-read
                // the physical authority while still holding the canonical migration
                // lock; never execute a rendered plan against a changed binding.
                if (context.AttachmentSchema is not null)
                {
                    var currentAttachmentSchema = await PostgresAttachmentSchema.ResolveAsync(
                        lockConnection, _metadataSchema, _migrations.Attachments!, allowPendingCreation: true,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    var currentBindings = AttachmentSchemaScriptProvider.Describe(
                        migrationsAssembly, _metadataSchema, currentAttachmentSchema, _migrations.Attachments!);
                    if (!bindings.SequenceEqual(currentBindings))
                    {
                        var error = new InvalidOperationException("Attachment physical binding changed after migration planning; re-plan before applying.");
                        return DatabaseMigrationResult.Failed(error, error.Message);
                    }
                }

                var result = await PostgresMigrationDeadlockRetry.RunAsync(CreateCurrentUpgrader, cancellationToken, _logger)
                    .ConfigureAwait(false);
                var appliedScripts = result.Scripts.Select(script => script.Name).ToArray();

                if (!result.Successful)
                {
                    var error = result.Error ?? new InvalidOperationException("Database migration failed.");
                    return DatabaseMigrationResult.Failed(error, SafeMigrationFailureMessage, appliedScripts) with
                    {
                        FailedScript = string.IsNullOrWhiteSpace(result.ErrorScript?.Name)
                            ? null
                            : result.ErrorScript.Name.Trim(),
                    };
                }

                // Record the forward-compatibility declaration an older rollback reader re-verifies.
                // The planning engine still has the pre-upgrade journal cache, so load the journal
                // the successful attempt committed.
                var upgraded = CreateCurrentUpgrader();
                await RecordReaderCompatibilityDeclarationsAsync(lockConnection, upgraded, cancellationToken)
                    .ConfigureAwait(false);

                // A successful DbUp result is not sufficient evidence by itself: guarded migrations
                // may contain conditional/idempotent SQL. Reconcile the journal with required physical
                // objects/effects before reporting readiness or an upgrade receipt.
                if (usesCanonicalMigrationRoots)
                {
                    await (readerVerified.Count == 0
                        ? _schemaGuard.VerifyAsync(lockConnection, cancellationToken)
                        : _schemaGuard.VerifyAsync(lockConnection, readerVerified, cancellationToken)).ConfigureAwait(false);
                }

                return DatabaseMigrationResult.Succeeded(appliedScripts);
            }
            catch (Exception ex) when (ex is DatabaseSchemaFloorException or DatabaseSchemaCompatibilityException
                or DatabaseUpgradeNotSupportedException or AttachmentSchemaBindingException)
            {
                return DatabaseMigrationResult.Failed(ex, ex.Message);
            }
        }
        catch (MigrationAdvisoryLockTimeoutException ex)
        {
            return DatabaseMigrationResult.Failed(ex, ex.Message);
        }
    }

    private static void ValidateArguments(string connectionString, Assembly migrationsAssembly)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Connection string is required.", nameof(connectionString));
        }

        ArgumentNullException.ThrowIfNull(migrationsAssembly);
    }

    // Unpooled: the migration lock is a session advisory lock and migration scripts may SET
    // session state. Behind RDS Proxy either pins the proxy session, and a pooled connection
    // would keep that pin after the host starts, through every Lambda freeze.
    internal static string BuildMigrationConnectionString(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString)
        {
            SearchPath = "public",
            Pooling = false,
        }.ConnectionString;

    private static async Task<IReadOnlySet<string>> VerifyReaderCompatibilityAsync(
        UpgradeEngine upgrader,
        Assembly migrationsAssembly,
        bool canonical,
        NpgsqlConnection? openConnection,
        string connectionString,
        CancellationToken cancellationToken)
    {
        // Include every known script, even conditionally omitted raster/adoption scripts. A
        // journal entry for a known-but-disabled script is not evidence of a newer reader.
        var known = migrationsAssembly.GetManifestResourceNames().ToHashSet(StringComparer.Ordinal);
        if (canonical)
        {
            known.UnionWith(typeof(PostgresDatabaseMigrationRunner).Assembly.GetManifestResourceNames());
        }

        var unknown = upgrader.GetExecutedScripts().Where(name => !known.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length == 0)
        {
            return _noReaderVerifiedMigrations;
        }

        // The reader's own schema number is its highest application migration; provider-root
        // numbering is independent and never raises it.
        var migrationReader = new MigrationReader(
            MigrationReaderCompatibility.ReaderSchemaOf(migrationsAssembly.GetManifestResourceNames().Where(IsSqlScript)),
            known);
        if (openConnection is not null)
        {
            return await PostgresReaderCompatibilityJournal.QualifyAsync(
                openConnection, unknown, migrationReader, cancellationToken).ConfigureAwait(false);
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await PostgresReaderCompatibilityJournal.QualifyAsync(
            connection, unknown, migrationReader, cancellationToken).ConfigureAwait(false);
    }

    private static bool IsSqlScript(string name) => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);

    internal static async Task RecordReaderCompatibilityDeclarationsAsync(
        NpgsqlConnection connection,
        UpgradeEngine upgrader,
        CancellationToken cancellationToken)
    {
        if (!await PostgresReaderCompatibilityJournal.TableExistsAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var executed = upgrader.GetExecutedScripts().ToHashSet(StringComparer.Ordinal);
        var declared = new HashSet<string>(StringComparer.Ordinal);
        await using (var existing = new NpgsqlCommand($"SELECT script_name FROM {ReaderCompatibilityTable}", connection))
        await using (var reader = await existing.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                declared.Add(reader.GetString(0));
            }
        }

        var pending = upgrader.GetDiscoveredScripts()
            .Where(script => executed.Contains(script.Name) && !declared.Contains(script.Name))
            .Select(script => MigrationReaderCompatibility.Declare(script.Name, script.Contents))
            .ToArray();
        await RecordReaderCompatibilityDeclarationsAsync(connection, pending, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task RecordReaderCompatibilityDeclarationsAsync(
        NpgsqlConnection connection,
        IReadOnlyList<MigrationReaderCompatibilityDeclaration> declarations,
        CancellationToken cancellationToken)
    {
        if (declarations.Count == 0)
        {
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var declaration in declarations)
        {
            await using var insert = new NpgsqlCommand(
                $"""
                INSERT INTO {ReaderCompatibilityTable}
                    (script_name, declaration_format, classification, script_sha256, min_reader_schema, script_text)
                VALUES (@name, @format, @classification, @sha256, @min_reader_schema, @text)
                ON CONFLICT (script_name) DO NOTHING
                """,
                connection,
                transaction);
            _ = insert.Parameters.AddWithValue("name", declaration.ScriptName);
            _ = insert.Parameters.AddWithValue("format", declaration.DeclarationFormat);
            _ = insert.Parameters.AddWithValue("classification", declaration.Classification);
            _ = insert.Parameters.AddWithValue("sha256", declaration.ScriptSha256);
            _ = insert.Parameters.AddWithValue("min_reader_schema", declaration.MinReaderSchema);
            _ = insert.Parameters.AddWithValue("text", declaration.ScriptText);
            _ = await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitSafelyAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed record ResolvedMigrationContext
    {
        public bool IncludeRasterProviderMigrations { get; init; }

        public bool HasPostDropPayloadRasterData { get; init; }

        public string? AttachmentSchema { get; init; }

        public string? RegistrySchema { get; init; }
    }

    private sealed record UpgraderSpec
    {
        public required string ConnectionString { get; init; }

        public required Assembly MigrationsAssembly { get; init; }

        public required string MetadataSchemaVariable { get; init; }

        public bool IncludeRasterProviderMigrations { get; init; }

        public bool HasPostDropPayloadRasterData { get; init; }

        public string? RasterExternalStorageMigration { get; init; }

        public bool IncludeConfiguredSchemaAdoption { get; init; }

        public required string ConfiguredSchemaAdoptionMigration { get; init; }

        public string? AttachmentSchema { get; init; }

        public PostgresAttachmentMigrationContract? AttachmentContract { get; init; }

        public IReadOnlyList<HonuaResidentTableBinding>? ResidentTableBindings { get; init; }

        public string? ConfiguredRegistryAdoptionMigration { get; init; }

        public string? RegistrySchema { get; init; }

        public string? ConfiguredFeatureStoreAdoptionMigration { get; init; }

        public string? ConfiguredFeatureStoreMetadataAdoptionMigration { get; init; }

        public string? ConfiguredFeatureStoreGlobalIdSyncAdoptionMigration { get; init; }

        public ILogger Logger { get; init; } = NullLogger.Instance;
    }

    private async Task<ResolvedMigrationContext> ResolveMigrationContextAsync(
        NpgsqlConnection? connection,
        CancellationToken cancellationToken)
    {
        if (connection is null)
        {
            return new ResolvedMigrationContext();
        }

        var includeRasterProviderMigrations = await HasPostGisRasterAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        var hasPostDropPayloadRasterData = await HasPostDropPayloadRasterDataAsync(
            connection,
            _metadataSchema,
            cancellationToken).ConfigureAwait(false);
        var attachmentSchema = await PostgresAttachmentSchema.ResolveAsync(
            connection, _metadataSchema, _migrations.Attachments!, allowPendingCreation: true, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var registrySchema = await ResolveRegistrySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        return new ResolvedMigrationContext
        {
            IncludeRasterProviderMigrations = includeRasterProviderMigrations,
            HasPostDropPayloadRasterData = hasPostDropPayloadRasterData,
            AttachmentSchema = attachmentSchema,
            RegistrySchema = registrySchema,
        };
    }

    private UpgradeEngine CreateUpgrader(
        string migrationConnectionString,
        Assembly migrationsAssembly,
        ResolvedMigrationContext context)
        => BuildUpgraderCore(new UpgraderSpec
        {
            ConnectionString = migrationConnectionString,
            MigrationsAssembly = migrationsAssembly,
            MetadataSchemaVariable = _metadataSchemaVariable,
            IncludeRasterProviderMigrations = context.IncludeRasterProviderMigrations,
            HasPostDropPayloadRasterData = context.HasPostDropPayloadRasterData,
            RasterExternalStorageMigration = _migrations.RasterExternalStorageMigration,
            IncludeConfiguredSchemaAdoption = _includeConfiguredSchemaAdoption,
            ConfiguredSchemaAdoptionMigration = _migrations.ConfiguredSchemaAdoptionMigration,
            AttachmentSchema = context.AttachmentSchema,
            AttachmentContract = _migrations.Attachments,
            ResidentTableBindings = _migrations.ResidentTables,
            ConfiguredRegistryAdoptionMigration = _migrations.ConfiguredRegistryAdoptionMigration,
            RegistrySchema = context.RegistrySchema,
            ConfiguredFeatureStoreAdoptionMigration = _migrations.ConfiguredFeatureStoreAdoptionMigration,
            ConfiguredFeatureStoreMetadataAdoptionMigration = _migrations.ConfiguredFeatureStoreMetadataAdoptionMigration,
            ConfiguredFeatureStoreGlobalIdSyncAdoptionMigration = _migrations.ConfiguredFeatureStoreGlobalIdSyncAdoptionMigration,
            Logger = _logger,
        });

    internal static UpgradeEngine BuildUpgrader(
        string connectionString,
        Assembly migrationsAssembly,
        string metadataSchemaVariable,
        bool includeRasterProviderMigrations,
        bool includeConfiguredSchemaAdoption,
        string configuredSchemaAdoptionMigration,
        string? attachmentSchema = null,
        PostgresAttachmentMigrationContract? attachmentContract = null,
        IReadOnlyList<HonuaResidentTableBinding>? residentTableBindings = null,
        string? configuredRegistryAdoptionMigration = null,
        string? registrySchema = null,
        string? configuredFeatureStoreAdoptionMigration = null,
        string? configuredFeatureStoreMetadataAdoptionMigration = null)
        => BuildUpgraderCore(new UpgraderSpec
        {
            ConnectionString = connectionString,
            MigrationsAssembly = migrationsAssembly,
            MetadataSchemaVariable = metadataSchemaVariable,
            IncludeRasterProviderMigrations = includeRasterProviderMigrations,
            IncludeConfiguredSchemaAdoption = includeConfiguredSchemaAdoption,
            ConfiguredSchemaAdoptionMigration = configuredSchemaAdoptionMigration,
            AttachmentSchema = attachmentSchema,
            AttachmentContract = attachmentContract,
            ResidentTableBindings = residentTableBindings,
            ConfiguredRegistryAdoptionMigration = configuredRegistryAdoptionMigration,
            RegistrySchema = registrySchema,
            ConfiguredFeatureStoreAdoptionMigration = configuredFeatureStoreAdoptionMigration,
            ConfiguredFeatureStoreMetadataAdoptionMigration = configuredFeatureStoreMetadataAdoptionMigration,
        });

    private static UpgradeEngine BuildUpgraderCore(UpgraderSpec spec)
    {
        var connectionManager = new LockTimeoutConnectionManager(
            new PostgresqlConnectionManager(spec.ConnectionString),
            DefaultMigrationLockTimeout);
        var builder = DeployChanges.To
            .PostgresqlDatabase(connectionManager)
            .JournalToPostgresqlTable("public", "schema_versions")
            .WithVariable("HonuaSchema", spec.MetadataSchemaVariable)
            .WithExecutionTimeout(DefaultMigrationExecutionTimeout)
            .WithTransaction()
            .LogTo(spec.Logger);
        foreach (var (name, body) in RasterSamplingSql.MigrationVariables())
            builder = builder.WithVariable(name, body);

        // Production has two canonical numbered roots: provider schema and server schema.
        // Synthetic migration assemblies used by the safety-gate tests remain intentionally
        // isolated and must not pull PostGIS migrations into their plain-PostgreSQL fixture.
        var migrationAssemblies = spec.IncludeRasterProviderMigrations
            ? new[] { typeof(PostgresDatabaseMigrationRunner).Assembly, spec.MigrationsAssembly }
            : new[] { spec.MigrationsAssembly };

        foreach (var assembly in migrationAssemblies)
        {
            builder.WithScripts(CreateAssemblyScriptProvider(assembly, spec));
        }

        return builder
            .WithScriptNameComparer(_migrationScriptNameComparer)
            .Build();
    }

    private static IScriptProvider CreateAssemblyScriptProvider(Assembly assembly, UpgraderSpec spec)
    {
        var bindsResidentTablesToHonua = !string.Equals(spec.MetadataSchemaVariable,
            SchemaSearchPath.ValidateAndQuote(HonuaResidentTableScriptProvider.ResidentSchema), StringComparison.Ordinal);
        // Configured-schema adoption is a contract-phase move that only has meaning for a
        // non-default Database:Schema. Omitting it at discovery time keeps an
        // existing default-schema upgrade out of the nonce gate altogether.
        var provider = new EmbeddedScriptProvider(assembly,
            name => name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase) &&
                (spec.IncludeConfiguredSchemaAdoption ||
                 (!string.Equals(name, spec.ConfiguredSchemaAdoptionMigration, StringComparison.Ordinal) &&
                  !string.Equals(name, spec.ConfiguredRegistryAdoptionMigration, StringComparison.Ordinal) &&
                  !string.Equals(name, spec.ConfiguredFeatureStoreAdoptionMigration, StringComparison.Ordinal) &&
                  !string.Equals(name, spec.ConfiguredFeatureStoreMetadataAdoptionMigration, StringComparison.Ordinal) &&
                  !string.Equals(name, spec.ConfiguredFeatureStoreGlobalIdSyncAdoptionMigration, StringComparison.Ordinal))));
        IScriptProvider featureStoreBoundProvider = new FeatureStoreSchemaScriptProvider(provider);
        IScriptProvider schemaBoundProvider = bindsResidentTablesToHonua && spec.ResidentTableBindings is { Count: > 0 }
            ? new HonuaResidentTableScriptProvider(featureStoreBoundProvider, spec.ResidentTableBindings)
            : featureStoreBoundProvider;
        if (spec.RegistrySchema is not null && spec.RegistrySchema != PostgresSchemaConfiguration.DefaultMetadataSchema)
        {
            schemaBoundProvider = new RegistrySchemaScriptProvider(schemaBoundProvider, spec.RegistrySchema);
        }

        if (spec.HasPostDropPayloadRasterData && spec.RasterExternalStorageMigration is { } externalStorageMigration)
        {
            schemaBoundProvider = new PostDropRasterPayloadScriptProvider(schemaBoundProvider, externalStorageMigration);
        }

        return spec.AttachmentSchema is null
            ? schemaBoundProvider
            : new AttachmentSchemaScriptProvider(schemaBoundProvider, spec.AttachmentSchema, spec.MigrationsAssembly,
                spec.AttachmentContract ?? throw new InvalidOperationException("Canonical attachment identities were not supplied."));
    }

    private static async Task<bool> HasPostDropPayloadRasterDataAsync(
        NpgsqlConnection connection,
        string metadataSchema,
        CancellationToken cancellationToken)
    {
        var schemas = string.Equals(metadataSchema, PostgresSchemaConfiguration.DefaultMetadataSchema, StringComparison.Ordinal)
            ? new[] { metadataSchema }
            : new[] { metadataSchema, PostgresSchemaConfiguration.DefaultMetadataSchema };
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = ANY(@schemas)
                  AND c.relname = 'raster_data'
                  AND c.relkind = 'r'
                  AND NOT EXISTS (
                      SELECT 1
                      FROM pg_catalog.pg_attribute a
                      WHERE a.attrelid = c.oid
                        AND a.attname = 'raster'
                        AND NOT a.attisdropped)
                  AND EXISTS (
                      SELECT 1
                      FROM pg_catalog.pg_attribute a
                      WHERE a.attrelid = c.oid
                        AND a.attname = 'convex_hull'
                        AND NOT a.attisdropped))
            """;
        command.Parameters.AddWithValue("schemas", schemas);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
    }

    private async Task<string> ResolveRegistrySchemaAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT to_regclass(@configured) IS NOT NULL AND to_regclass('honua.layers') IS NULL";
        command.Parameters.AddWithValue("configured", SchemaSearchPath.QualifyTable("layers", _metadataSchema));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true
            ? _metadataSchema : PostgresSchemaConfiguration.DefaultMetadataSchema;
    }

    private bool UsesCanonicalMigrationRoots(Assembly migrationsAssembly)
        => string.Equals(
            migrationsAssembly.GetName().Name,
            _migrations.ApplicationMigrationAssemblyName,
            StringComparison.Ordinal);

    private static async Task<bool> HasPostGisRasterAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_extension
                WHERE extname = 'postgis_raster')
            """;
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? false);
    }

    private sealed partial class MigrationScriptNameComparer : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var numberComparison = ReadMigrationNumber(x).CompareTo(ReadMigrationNumber(y));
            if (numberComparison != 0)
            {
                return numberComparison;
            }

            // At the same number, establish the core metadata schema before provider objects
            // that reference it (notably Honua.Postgres migration 001 -> honua.layers).
            var rootComparison = ReadRootOrder(x).CompareTo(ReadRootOrder(y));
            return rootComparison != 0 ? rootComparison : StringComparer.Ordinal.Compare(x, y);
        }

        private static int ReadMigrationNumber(string name)
        {
            var match = MigrationNumberPattern().Match(name);
            return match.Success && int.TryParse(
                match.Groups[1].Value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var number)
                ? number
                : int.MaxValue;
        }

        private static int ReadRootOrder(string name)
            => name.Contains(".Server.Migrations.", StringComparison.Ordinal) ? 0
                : name.Contains(".Postgres.Migrations.", StringComparison.Ordinal) ? 1
                : 0;

        [GeneratedRegex(@"(?:^|\.)0*(\d+)_", RegexOptions.CultureInvariant)]
        private static partial Regex MigrationNumberPattern();
    }

    internal static string BuildLockTimeoutSql(TimeSpan timeout)
    {
        var timeoutMs = Math.Max(1, (long)Math.Ceiling(timeout.TotalMilliseconds));
        return timeoutMs % 1000 == 0
            ? $"SET lock_timeout = '{timeoutMs / 1000}s'"
            : $"SET lock_timeout = '{timeoutMs}ms'";
    }

    internal sealed class LockTimeoutConnectionManager(IConnectionManager inner, TimeSpan lockTimeout) : IConnectionManager
    {
        public TransactionMode TransactionMode
        {
            get => inner.TransactionMode;
            set => inner.TransactionMode = value;
        }

        public bool IsScriptOutputLogged
        {
            get => inner.IsScriptOutputLogged;
            set => inner.IsScriptOutputLogged = value;
        }

        public int? ExecutionTimeoutSeconds
        {
            get => inner.ExecutionTimeoutSeconds;
            set => inner.ExecutionTimeoutSeconds = value;
        }

        public IDisposable OperationStarting(IUpgradeLog upgradeLog, List<SqlScript> executedScripts)
            => inner.OperationStarting(upgradeLog, executedScripts);

        public bool TryConnect(IUpgradeLog upgradeLog, out string errorMessage)
            => inner.TryConnect(upgradeLog, out errorMessage);

        public void ExecuteCommandsWithManagedConnection(Action<Func<IDbCommand>> action)
            => inner.ExecuteCommandsWithManagedConnection(dbCommandFactory =>
            {
                ApplyLockTimeout(dbCommandFactory);
                action(dbCommandFactory);
            });

        public T ExecuteCommandsWithManagedConnection<T>(Func<Func<IDbCommand>, T> actionWithResult)
            => inner.ExecuteCommandsWithManagedConnection(dbCommandFactory =>
            {
                ApplyLockTimeout(dbCommandFactory);
                return actionWithResult(dbCommandFactory);
            });

        public IEnumerable<string> SplitScriptIntoCommands(string scriptContents)
            => inner.SplitScriptIntoCommands(scriptContents);

        private void ApplyLockTimeout(Func<IDbCommand> dbCommandFactory)
        {
            using var command = dbCommandFactory();
            command.CommandText = BuildLockTimeoutSql(lockTimeout);
            _ = command.ExecuteNonQuery();
        }
    }

    private async Task<Exception?> TryRunBackupHookAsync(
        IReadOnlyList<MigrationScriptClassification> classifications,
        bool journalIsNonEmpty,
        string migrationRunId,
        CancellationToken cancellationToken)
    {
        var command = _safetyOptions.BackupCommand;
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        // Back up only when a contract-class (potentially destructive) script is about to apply on an
        // existing database. Fresh installs and additive-only (expand) upgrades never trigger the hook.
        if (!journalIsNonEmpty || !classifications.Any(c => c.IsBreaking))
        {
            return null;
        }

        var isWindows = OperatingSystem.IsWindows();
        var startInfo = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (isWindows)
        {
            // cmd.exe does not understand the backslash-escaped quotes ArgumentList emits, so pass the
            // command line raw using the canonical `/d /s /c "<command>"` form: /s makes cmd strip only
            // the first and last quote, preserving quoted paths inside the operator's command.
            startInfo.Arguments = $"/d /s /c \"{command}\"";
        }
        else
        {
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(command);
        }

        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var pendingContractScripts = GetPendingContractScripts(classifications);

        try
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                await RecordBackupHookOutcomeAsync(
                    BuildBackupHookResult(
                        BackupHookFailedOutcome,
                        succeeded: false,
                        startedAt,
                        stopwatch,
                        pendingContractScripts,
                        migrationRunId,
                        exitCode: null,
                        stderr: null),
                    cancellationToken).ConfigureAwait(false);

                return new InvalidOperationException(
                    "The pre-migration backup command (Database:MigrationSafety:BackupCommand) failed to " +
                    "start; the migration run was aborted before applying any contract-phase script.");
            }

            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_backupCommandTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                await RecordBackupHookOutcomeAsync(
                    BuildBackupHookResult(
                        BackupHookFailedOutcome,
                        succeeded: false,
                        startedAt,
                        stopwatch,
                        pendingContractScripts,
                        migrationRunId,
                        exitCode: null,
                        stderr: null),
                    CancellationToken.None).ConfigureAwait(false);

                return new TimeoutException(
                    $"The pre-migration backup command (Database:MigrationSafety:BackupCommand) exceeded " +
                    $"{_backupCommandTimeout.TotalMinutes:F0} minute(s) and was terminated; the migration run " +
                    "was aborted before applying any contract-phase script.");
            }

            var stderr = await stderrTask.ConfigureAwait(false);
            _ = await stdoutTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr)
                    ? string.Empty
                    : $" Details: {Truncate(stderr.Trim(), BackupHookStderrMaxLength)}";
                await RecordBackupHookOutcomeAsync(
                    BuildBackupHookResult(
                        BackupHookFailedOutcome,
                        succeeded: false,
                        startedAt,
                        stopwatch,
                        pendingContractScripts,
                        migrationRunId,
                        process.ExitCode,
                        string.IsNullOrWhiteSpace(stderr)
                            ? null
                            : Truncate(stderr.Trim(), BackupHookStderrMaxLength)),
                    cancellationToken).ConfigureAwait(false);

                return new InvalidOperationException(
                    "The pre-migration backup command (Database:MigrationSafety:BackupCommand) exited with " +
                    $"code {process.ExitCode}; the migration run was aborted (fail closed) before applying any " +
                    $"contract-phase script.{detail}");
            }

            await RecordBackupHookOutcomeAsync(
                BuildBackupHookResult(
                    BackupHookSucceededOutcome,
                    succeeded: true,
                    startedAt,
                    stopwatch,
                    pendingContractScripts,
                    migrationRunId,
                    process.ExitCode,
                    stderr: null),
                cancellationToken).ConfigureAwait(false);

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordBackupHookOutcomeAsync(
                BuildBackupHookResult(
                    BackupHookFailedOutcome,
                    succeeded: false,
                    startedAt,
                    stopwatch,
                    pendingContractScripts,
                    migrationRunId,
                    exitCode: null,
                    stderr: null),
                cancellationToken).ConfigureAwait(false);

            return new InvalidOperationException(
                "The pre-migration backup command (Database:MigrationSafety:BackupCommand) could not be run; " +
                "the migration run was aborted (fail closed) before applying any contract-phase script.",
                ex);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            Debug.WriteLine(caughtException);
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";

    private static string[] GetPendingContractScripts(IReadOnlyList<MigrationScriptClassification> classifications)
        => classifications
            .Where(classification => classification.IsBreaking)
            .Select(classification => classification.ScriptName)
            .ToArray();

    private static DatabaseMigrationBackupHookResult BuildBackupHookResult(
        string outcome,
        bool succeeded,
        DateTimeOffset startedAt,
        Stopwatch stopwatch,
        IReadOnlyList<string> pendingContractScripts,
        string migrationRunId,
        int? exitCode,
        string? stderr)
    {
        stopwatch.Stop();
        return new DatabaseMigrationBackupHookResult
        {
            Outcome = outcome,
            Succeeded = succeeded,
            StartedAt = startedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            DurationMilliseconds = Math.Max(0, stopwatch.ElapsedMilliseconds),
            ExitCode = exitCode,
            Stderr = stderr,
            PendingContractScripts = pendingContractScripts,
            MigrationRunId = migrationRunId,
            CorrelationId = migrationRunId
        };
    }

    private async Task RecordBackupHookOutcomeAsync(
        DatabaseMigrationBackupHookResult result,
        CancellationToken cancellationToken)
    {
        if (_backupHookRecorder is null)
        {
            return;
        }

        try
        {
            await _backupHookRecorder.RecordAsync(result, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
        {
            Debug.WriteLine(caughtException);
        }
    }
}

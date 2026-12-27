// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane.Executors;
using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.ControlPlane;

internal static class PreMigrationRestoreRegistration
{
    public static IServiceCollection AddPreMigrationRestore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RestoreCellOptions>()
            .Bind(configuration.GetSection(RestoreCellOptions.SectionName));
        services.AddSingleton<DeployOperationExecutor>();
        services.AddSingleton<ISchemaJournal, PostgresSchemaJournal>();
        services.AddSingleton<IRevisionSchemaCatalog, ConfiguredRevisionSchemaCatalog>();
        services.AddSingleton<IPreMigrationRestoreAudit, FilePreMigrationRestoreAudit>();
        services.AddSingleton<IServingCustomerProbe, HttpServingCustomerProbe>();
        services.AddSingleton<IRestoredSchemaProbe, JournalRestoredSchemaProbe>();
        services.AddSingleton<PreMigrationRestoreAssessmentService>();
        services.AddSingleton<PreMigrationRestoreExecutionService>();
        services.AddSingleton<PreMigrationRestoreCoordinator>();
        services.AddSingleton<DurableRestoreQueue>();
        services.AddSingleton(static provider => new DurableRestoreCompletionVerifier(
            provider.GetRequiredService<IRestoredSchemaProbe>(),
            provider.GetRequiredService<IRevisionSchemaCatalog>(),
            provider.GetRequiredService<IServingCustomerProbe>(),
            provider.GetRequiredService<IPreMigrationRestoreAudit>(),
            provider.GetRequiredService<IConnectionSecretRetarget>(),
            provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RestoreCellOptions>>())
        {
            ControlPlaneMirror = CreateControlPlaneMirror(provider)
        });
        services.AddSingleton<DurableRestoreWorker>();
        services.AddSingleton<IPreMigrationRestoreReconciler>(static provider => provider.GetRequiredService<DurableRestoreWorker>());
#if !HONUA_EXCLUDE_AWS
        services.AddSingleton<IRdsSnapshotRestore, AwsRdsSnapshotRestoreAdapter>();
        services.AddSingleton<IConnectionSecretRetarget, AwsSecretHostRetarget>();
        services.AddSingleton<IRestoredConnectionOpener, AwsRestoredConnectionOpener>();
#else
        services.AddSingleton<IRdsSnapshotRestore, UnconfiguredRdsSnapshotRestore>();
        services.AddSingleton<IConnectionSecretRetarget, UnconfiguredConnectionSecretRetarget>();
        services.AddSingleton<IRestoredConnectionOpener, UnconfiguredRestoredConnectionOpener>();
#endif
        return services;
    }

    private static PostgresRestoredControlPlaneMirror? CreateControlPlaneMirror(IServiceProvider provider)
    {
        var database = provider.GetService<JobStoreDatabase>();
        var operations = provider.GetService<WorkflowOperationRetention>();
        var proposals = provider.GetService<Microsoft.Extensions.Options.IOptions<ControlPlaneRetentionOptions>>();
        if (database is null || operations is null || proposals is null)
        {
            return null;
        }

        return new PostgresRestoredControlPlaneMirror(
            new RestoredMirrorConnection(
                provider.GetRequiredService<IRestoredConnectionOpener>(),
                provider.GetRequiredService<IConnectionSecretRetarget>(),
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RestoreCellOptions>>()),
            new RestoredMirrorTables(database, operations, proposals));
    }
}

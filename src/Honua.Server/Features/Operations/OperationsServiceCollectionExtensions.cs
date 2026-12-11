// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Security.Admission;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Honua.Server.Startup;

namespace Honua.Server.Features.Operations;

internal static class OperationsServiceCollectionExtensions
{
    public static IServiceCollection AddOperationsToolset(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        services.AddAiExecutionAdmission(configuration);
        services.AddPostgresSharedState(configuration);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<OperationLineageAttestationStore>();
        if (environment.IsDevelopment() || environment.IsEnvironment("Test"))
        {
            services.TryAddSingleton<IOperationSecretStore, VolatileOperationSecretStore>();
        }
        else
        {
            services.TryAddSingleton<IOperationSecretStore>(sp =>
                sp.GetService<Npgsql.NpgsqlDataSource>() is not null
                    ? sp.GetRequiredService<PostgresOperationSecretStore>()
                    : new UnavailableOperationSecretStore());
        }
        services.TryAddScoped<IOperationApprovalBridge, AdminOperationApprovalBridge>();
        // The real verifier's constructor requires the durable proposal store, and the
        // dispatcher requires a verifier, so hosts composed without the store would
        // fail ValidateOnBuild at boot. Selection happens at RESOLUTION time, not
        // registration time: test fixtures legitimately add the store after this
        // method runs (post-Program ConfigureServices), and a registration-time
        // snapshot would lock them onto the refusing verifier forever. Hosts whose
        // final composition lacks the store get the fail-closed verifier: replay can
        // never verify without the durable authority.
        services.TryAddScoped<IOperationApprovalReplayVerifier>(sp =>
            sp.GetService<Honua.Core.Features.ControlPlane.Abstractions.IOperationProposalStore>() is { } proposalStore &&
            Honua.Core.Features.ControlPlane.UnavailableOperationProposalStore.IsDurable(proposalStore)
                ? new OperationApprovalReplayVerifier(proposalStore)
                : new UnavailableOperationApprovalReplayVerifier());
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IOperationApprovalRequestMapper, ServicePublishApprovalRequestMapper>());
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(WorkflowRollbackApprovalRegistrationMarker)))
        {
            services.AddSingleton<WorkflowRollbackApprovalRegistrationMarker>();
            services.AddSingleton<IOperationApprovalRequestMapper>(
                new WorkflowRollbackApprovalRequestMapper(WorkflowRollbackOperations.Deploy));
            services.AddSingleton<IOperationApprovalRequestMapper>(
                new WorkflowRollbackApprovalRequestMapper(WorkflowRollbackOperations.CoordinatedRelease));
        }
        foreach (var operationId in new[]
                 {
                     StudioDraftOperations.Create,
                     StudioDraftOperations.Update,
                     StudioDraftOperations.RestoreRevision,
                     StudioDraftOperations.Delete,
                     StudioDraftOperations.Validate,
                     StudioDraftOperations.PreviewPlan,
                     StudioDraftOperations.SaveVersion,
                     StudioDraftOperations.CreatePublicationRequest,
                     StudioDraftOperations.ReopenVersion,
                     StudioDraftOperations.Rollback,
                 })
        {
            services.AddSingleton<IOperationApprovalRequestMapper>(
                new StudioDraftApprovalRequestMapper(operationId));
        }
        if (environment.IsDevelopment() || environment.IsEnvironment("Test"))
        {
            services.TryAddSingleton<IOperationInstanceStore, VolatileOperationInstanceStore>();
        }
        else
        {
            services.TryAddSingleton<IOperationInstanceStore>(sp =>
                sp.GetService<Npgsql.NpgsqlDataSource>() is not null
                    ? sp.GetRequiredService<PostgresOperationInstanceStore>()
                    : new UnavailableOperationInstanceStore());
            // The durable-runtime validator and proposal reconcilers stay gated on a REAL
            // proposal store. The fail-closed placeholder keeps governed admin catalogs
            // available without advertising a durable runtime.
            if (services.Any(descriptor => descriptor.ServiceType ==
                    typeof(Honua.Core.Features.ControlPlane.Abstractions.IOperationProposalStore) &&
                    descriptor.ImplementationType != typeof(Honua.Core.Features.ControlPlane.UnavailableOperationProposalStore) &&
                    descriptor.ImplementationInstance is not Honua.Core.Features.ControlPlane.UnavailableOperationProposalStore))
            {
                services.AddHostedService<OperationRuntimeStartupValidator>();
                // Janitor sweeps open the database on an interval. The event-handler
                // Lambdas are invoked to run one tick, then release their pool.
                if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
                {
                    services.AddHostedService<PlannedProposalReconciler>();
                    services.AddHostedService<QueuedOperationReconciler>();
                }
            }
        }
        services.TryAddSingleton<IOperationEnvelopeFactory>(sp =>
            new ScopedOperationEnvelopeFactory(
                sp.GetRequiredService<IServiceScopeFactory>(),
                environment.IsEnvironment("Test")));

        // Grounding catalog: descriptor providers aggregated by the catalog.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IOperationDescriptorProvider, ServerOperationDescriptorProvider>());
        services.TryAddSingleton<IOperationCatalog>(sp =>
            new OperationCatalog(
                sp.GetServices<IOperationDescriptorProvider>(),
                sp.GetRequiredService<TimeProvider>()));

        if (!services.Any(descriptor => descriptor.ServiceType == typeof(AiAdmissionControlRegistrationMarker)))
        {
            services.AddSingleton<AiAdmissionControlRegistrationMarker>();
            services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
            foreach (var controlId in AiAdmissionControlOperation.Actions.Keys)
            {
                services.AddDeferredOperationExecutor(controlId, provider => new AiAdmissionControlExecutor(controlId, provider));
                services.AddSingleton<IOperationApprovalRequestMapper>(new AiAdmissionControlApprovalMapper(controlId));
            }
        }

        services.TryAddDeferredOperationExecutor<StylePresetExecutor>(StylePresetOperation.OperationId);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperationApprovalRequestMapper, StylePresetApprovalMapper>());
        services.TryAddDeferredOperationExecutor<AgentToolCallExecutor>(Honua.Ai.Protocols.Mcp.Tools.McpApprovedToolCall.OperationId);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperationApprovalRequestMapper, AgentToolCallApprovalMapper>());
        AddStagedImportOperations(services);

        // Enumerate operation identities without resolving unrelated actuator dependencies.
        services.TryAddDeferredOperationExecutor<DeferredServicePublishExecutor>(ServicePublishOperation.OperationId);
        services.TryAddScoped<Honua.Core.Features.ControlPlane.Abstractions.IOperationProposalSettlement, ServicePublishProposalSettlement>();
        services.AddServerInstanceIdentity();
        services.TryAddDeferredOperationExecutor<AdminServerStatusExecutor>(AdminServerStatusExecutor.OperationName);
        services.TryAddDeferredOperationExecutor<StudioDraftCreateExecutor>(StudioDraftOperations.Create);
        services.TryAddDeferredOperationExecutor<StudioDraftUpdateExecutor>(StudioDraftOperations.Update);
        services.TryAddDeferredOperationExecutor<StudioDraftRestoreRevisionExecutor>(StudioDraftOperations.RestoreRevision);
        services.TryAddDeferredOperationExecutor<StudioDraftDeleteExecutor>(StudioDraftOperations.Delete);
        services.TryAddDeferredOperationExecutor<StudioDraftValidateExecutor>(StudioDraftOperations.Validate);
        services.TryAddDeferredOperationExecutor<StudioDraftPreviewPlanExecutor>(StudioDraftOperations.PreviewPlan);
        services.TryAddDeferredOperationExecutor<StudioSaveVersionExecutor>(StudioDraftOperations.SaveVersion);
        services.TryAddDeferredOperationExecutor<StudioCreatePublicationRequestExecutor>(StudioDraftOperations.CreatePublicationRequest);
        services.TryAddDeferredOperationExecutor<StudioReopenVersionExecutor>(StudioDraftOperations.ReopenVersion);
        services.TryAddDeferredOperationExecutor<StudioRollbackExecutor>(StudioDraftOperations.Rollback);
        services.TryAddDeferredOperationExecutor<DeployRollbackOperationExecutor>(WorkflowRollbackOperations.Deploy);
        services.TryAddDeferredOperationExecutor<CoordinatedReleaseRollbackOperationExecutor>(WorkflowRollbackOperations.CoordinatedRelease);
        services.TryAddScoped<IStudioDraftMutationRuntime, StudioDraftMutationRuntime>();

        // True on every production topology: hosts with a database register the durable store and
        // hosts without one register UnavailableOperationProposalStore, so the governed admin
        // tools advertise everywhere and approval-gated calls refuse at call time with the
        // typed capability-unavailable outcome (the approval bridge finds no gateway).
        var hasProposalStore = services.Any(descriptor => descriptor.ServiceType ==
            typeof(Honua.Core.Features.ControlPlane.Abstractions.IOperationProposalStore));
        if (hasProposalStore &&
            !services.Any(descriptor => descriptor.ServiceType == typeof(AdminConnectImportRegistrationMarker)))
        {
            services.AddSingleton<AdminConnectImportRegistrationMarker>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperationDescriptorProvider,
                AdminConnectImportOperationDescriptorProvider>());
            foreach (var definition in AdminConnectImportOperationCatalog.Definitions)
            {
                if (definition.SideEffect != Honua.Core.Features.Operations.Domain.OperationSideEffectClass.ReadOnly)
                {
                    services.AddSingleton<IOperationApprovalRequestMapper>(
                        new AdminConnectImportApprovalRequestMapper(definition));
                }
                services.AddDeferredOperationExecutor(definition.OperationId, sp => new AdminConnectImportOperationExecutor(
                    definition,
                    new AdminConnectImportDependencies
                    {
                        HttpClientFactory = sp.GetRequiredService<IHttpClientFactory>(),
                        HttpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>(),
                        AdminApiKeyStore = sp.GetRequiredService<Honua.Infrastructure.Authentication.IAdminApiKeyStore>(),
                        Clock = sp.GetRequiredService<TimeProvider>(),
                        LineageAttestationStore = sp.GetRequiredService<OperationLineageAttestationStore>(),
                        SecretReferences = sp.GetRequiredService<Honua.Core.Features.Security.Abstractions.IRequestSecretReferenceResolver>(),
                        ImportJobs = sp.GetService<Honua.Core.Features.FileImport.Abstractions.IImportJobService>(),
                    }));
            }
            AdminOperationLoopbackTls.AddClient(services, AdminConnectImportOperationExecutor.HttpClientName);
            services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        }

        if (hasProposalStore &&
            !services.Any(descriptor => descriptor.ServiceType == typeof(AdminApiOperationRegistrationMarker)))
        {
            services.AddSingleton<AdminApiOperationRegistrationMarker>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperationDescriptorProvider,
                AdminApiOperationDescriptorProvider>());
            foreach (var definition in AdminApiOperationCatalog.Definitions)
            {
                if (definition.Destructive)
                {
                    services.AddSingleton<IOperationApprovalRequestMapper>(
                        sp => new AdminApiOperationApprovalRequestMapper(
                            definition,
                            sp.GetRequiredService<IOperationSecretStore>()));
                }
                if (Honua.Server.Features.Infrastructure.Authentication.FolderOperationCredential.IsFolderMutation(definition.OperationId))
                {
                    services.AddDeferredOperationExecutor(definition.OperationId, sp => new FolderOperationExecutor(
                        definition, sp, sp.GetRequiredService<IHttpContextAccessor>()));
                    continue;
                }
                services.AddDeferredOperationExecutor(definition.OperationId, sp => new AdminApiOperationExecutor(
                    definition,
                    sp.GetRequiredService<IHttpClientFactory>(),
                    sp.GetRequiredService<IHttpContextAccessor>(),
                    sp.GetRequiredService<Honua.Infrastructure.Authentication.IAdminApiKeyStore>(),
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<OperationLineageAttestationStore>())
                {
                    LayerPublishJobs = sp.GetService<Honua.Core.Features.Admin.Abstractions.ILayerPublishJobs>()
                });
            }
            services.AddHttpClient(AdminApiOperationExecutor.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
            }).ConfigurePrimaryHttpMessageHandler(AdminOperationLoopbackTls.CreateHandler);
            services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        }

        // Legacy adapters register UNCONDITIONALLY and resolve their control-plane
        // actuator at USE time. A registration-time services.Any gate would be an
        // ordering snapshot: hosts that register control-plane executors after
        // AddOperationsToolset (post-Program ConfigureServices) would get no
        // adapters, so the dispatcher would have no compatibility actuator and
        // converge would return NotSupported with null operation ids (the same
        // ordering hazard as the replay verifier above). The marker keeps repeated
        // AddOperationsToolset calls idempotent; degraded hosts get a typed
        // use-time refusal from the adapter.
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(LegacyAdapterRegistrationMarker)))
        {
            services.AddSingleton<LegacyAdapterRegistrationMarker>();
            AddLegacyAdapter(services, Honua.Core.Features.Guardrails.Domain.OperationClass.Deploy);
            AddLegacyAdapter(services, Honua.Core.Features.Guardrails.Domain.OperationClass.AdminConfigChange);
            AddLegacyAdapter(services, Honua.Core.Features.Guardrails.Domain.OperationClass.MetadataRelease);
            AddLegacyAdapter(services, Honua.Core.Features.Guardrails.Domain.OperationClass.Geoprocess);
        }

        foreach (var definition in AdminOperateOperationCatalog.Definitions)
        {
            var descriptor = AdminOperateOperationCatalog.Descriptors.Single(
                item => item.OperationId == definition.OperationId);
            if (descriptor.ApprovalModel != Honua.Core.Features.Operations.Domain.OperationApprovalModel.None ||
                Honua.Core.Features.Operations.Policy.AgentApprovalRule.RequiresApproval(descriptor))
            {
                services.AddSingleton<IOperationApprovalRequestMapper>(
                    sp => new AdminOperateOperationApprovalRequestMapper(
                        definition,
                        sp.GetRequiredService<IOperationSecretStore>()));
            }
            services.AddDeferredOperationExecutor(definition.OperationId,
                sp => AdminOperateOperationExecutor.Create(sp, definition, descriptor));
        }

        AdminOperationLoopbackTls.AddClient(services, AdminOperateOperationExecutor.HttpClientName);
        services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();

        // One policy seam combines typed operation rules with the legacy guardrail ladder.
        // TryAdd preserves an explicitly registered stricter PDP supplied by a host.
        services
            .AddOptions<OperationPolicyOptions>()
            .Bind(configuration.GetSection(OperationPolicyOptions.SectionName));

        // Production appends the code-declared built-in administrator rules after the operator
        // rules (OperationPolicyBuiltInRules); the startup validator still requires an enabled,
        // fail-closed default so every other caller is denied without an operator rule.
        var productionEnvironment = environment.IsProduction();
        services.TryAddSingleton<IOperationPolicyDecisionPoint>(sp =>
        {
            var initiation = sp.GetService<OperationInitiationResolver>();
            return new CanonicalOperationPolicyDecisionPoint(
                new CanonicalOperationPolicyConfiguration(sp.GetRequiredService<IOptions<OperationPolicyOptions>>(), productionEnvironment),
                sp.GetRequiredService<Honua.Core.Features.Guardrails.Abstractions.IGuardrailLadder>(),
                initiation is null ? null : initiation.ResolveAsync);
        });
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, OperationPolicyStartupReporter>());

        // Dispatcher: resolves descriptor + executor, runs policy, executes on Allow.
        services.TryAddScoped<IOperationInvoker>(sp =>
            new OperationDispatcher(
                sp.GetRequiredService<IOperationCatalog>(),
                sp.GetServices<IOperationExecutor>(),
                sp.GetRequiredService<IOperationPolicyDecisionPoint>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<IOperationApprovalBridge>(),
                ComposeDispatcherInstanceStore(sp.GetRequiredService<IOperationInstanceStore>()),
                environment.IsEnvironment("Test")
                    ? new VolatileOperationAuditLog()
                    : sp.GetRequiredService<Honua.Core.Features.AuditLog.Abstractions.IAuditLog>(),
                new OperationActuationGuards
                {
                    ApprovalReplayVerifier = !Honua.Core.Features.ControlPlane.UnavailableOperationProposalStore.IsDurable(
                        sp.GetService<Honua.Core.Features.ControlPlane.Abstractions.IOperationProposalStore>())
                        ? null
                        : sp.GetRequiredService<IOperationApprovalReplayVerifier>(),
                    AgentAuthorityStore = sp.GetService<IAgentAuthorityStore>(),
                    ApprovalCoverageVerifier = sp.GetService<Honua.Core.Features.ControlPlane.Abstractions.IOperationProposalStore>() is { } proposalStore
                        && Honua.Core.Features.ControlPlane.UnavailableOperationProposalStore.IsDurable(proposalStore)
                            ? new AgentToolCallCoverageVerifier(
                                proposalStore, sp.GetRequiredService<IOperationApprovalReplayVerifier>(), sp)
                            : null,
                }));

        return services;
    }

    // Without a durable operation store, only these configure and style operations may run.
    internal static readonly IReadOnlyList<string> NonDurableDirectOperationIds =
    [
        ServicePublishOperation.OperationId,
        StylePresetOperation.OperationId,
        // Only direct policy-allowed controls use a transient generic envelope here.
        // Their actual ledger mutation and replay/audit receipt remain atomic and durable.
        // RequireApproval still needs the existing durable proposal infrastructure.
        "admin.ai.admission.initialize",
        "admin.ai.admission.policy-update",
        "admin.ai.admission.stop",
        "admin.ai.admission.resume",
    ];

    internal static IOperationInstanceStore ComposeDispatcherInstanceStore(IOperationInstanceStore store)
        => store is UnavailableOperationInstanceStore
            ? new NonDurableDirectOperationInstanceStore(store, NonDurableDirectOperationIds)
            : store;

    private static void AddLegacyAdapter(
        IServiceCollection services,
        Honua.Core.Features.Guardrails.Domain.OperationClass operationClass)
        => services.AddDeferredOperationExecutor(LegacyOperationIds.For(operationClass), sp =>
            new LegacyGatewayOperationAdapter(sp, operationClass));

    internal sealed class AiAdmissionControlRegistrationMarker;

    internal sealed class LegacyAdapterRegistrationMarker;

    internal sealed class AdminConnectImportRegistrationMarker;
    internal sealed class AdminApiOperationRegistrationMarker;
    internal sealed class WorkflowRollbackApprovalRegistrationMarker;
    internal sealed class StagedImportApprovalRegistrationMarker;

    // Preview a job artifact, then import it into fresh server-owned staging after approval.
    private static void AddStagedImportOperations(IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IOperationDescriptorProvider, StagedImportOperationDescriptorProvider>());
        services.TryAddDeferredOperationExecutor<Honua.Geoprocessing.StagedImportPreviewExecutor>(
            Honua.Geoprocessing.StagedImportOperation.PreviewOperationId);
        services.TryAddDeferredOperationExecutor<Honua.Geoprocessing.StagedImportExecutor>(
            Honua.Geoprocessing.StagedImportOperation.ImportOperationId);
        services.TryAddDeferredOperationExecutor<Honua.Geoprocessing.StagedImportDiscardExecutor>(
            Honua.Geoprocessing.StagedImportOperation.DiscardOperationId);
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(StagedImportApprovalRegistrationMarker)))
        {
            services.AddSingleton<StagedImportApprovalRegistrationMarker>();
            services.AddSingleton<IOperationApprovalRequestMapper>(
                new Honua.Geoprocessing.StagedImportApprovalMapper(Honua.Geoprocessing.StagedImportOperation.ImportOperationId));
            services.AddSingleton<IOperationApprovalRequestMapper>(
                new Honua.Geoprocessing.StagedImportApprovalMapper(Honua.Geoprocessing.StagedImportOperation.DiscardOperationId));
        }

        services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
    }
}

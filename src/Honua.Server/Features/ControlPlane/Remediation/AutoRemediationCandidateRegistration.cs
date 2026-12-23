// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.ControlPlane.Remediation;

internal sealed class AutoRemediationCandidateBudgets
{
    public AutoRemediationBudgetTracker StuckJobRequeue { get; } = new();

    public AutoRemediationBudgetTracker AlertDispatchDrain { get; } = new();
}

[OptionsValidator]
internal sealed partial class AutoRemediationCandidateOptionsValidator : IValidateOptions<AutoRemediationCandidateOptions>;

internal static class AutoRemediationCandidateRegistration
{
    internal static IServiceCollection AddAutoRemediationCandidates(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.TryAddSingleton<IValidateOptions<AutoRemediationCandidateOptions>, AutoRemediationCandidateOptionsValidator>();
        services.AddOptions<AutoRemediationCandidateOptions>()
            .Bind(configuration.GetSection(AutoRemediationCandidateOptions.SectionName))
            .ValidateOnStart();

        var options = configuration.GetSection(AutoRemediationCandidateOptions.SectionName)
            .Get<AutoRemediationCandidateOptions>();
        if (options is not { Enabled: true })
        {
            return services;
        }

        RegisterEnabledCandidates(services, options);
        return services;
    }

    private static void RegisterEnabledCandidates(
        IServiceCollection services,
        AutoRemediationCandidateOptions options)
    {
        services.TryAddSingleton<AutoRemediationCandidateBudgets>();
        services.TryAddScoped(static sp => new AutoRemediationGuard(
            sp.GetRequiredService<IOptionsMonitor<AutoRemediationCandidateOptions>>(),
            sp.GetRequiredService<IOptionsMonitor<OpsAutonomyOptions>>(),
            sp.GetRequiredService<TimeProvider>())
        {
            AuditLog = sp.GetService<IAuditLog>(),
            LeaseStore = sp.GetService<IExecutionJobStore>(),
            Logger = sp.GetService<ILogger<AutoRemediationGuard>>(),
        });

        if (options.StuckJobRequeueEnabled)
        {
            services.TryAddScoped(static sp => new StuckJobRequeueRemediationCandidate(
                sp.GetRequiredService<IJobQueue>(),
                sp.GetRequiredService<AutoRemediationGuard>())
            {
                Budget = sp.GetRequiredService<AutoRemediationCandidateBudgets>().StuckJobRequeue,
            });
        }

        if (options.AlertDispatchBacklogDrainEnabled)
        {
            services.TryAddScoped(static sp => new AlertDispatchBacklogDrainRemediationCandidate(
                sp.GetRequiredService<IAlertDispatchHealth>(),
                sp.GetRequiredService<IAlertDispatchStore>(),
                sp.GetRequiredService<AutoRemediationGuard>())
            {
                Budget = sp.GetRequiredService<AutoRemediationCandidateBudgets>().AlertDispatchDrain,
            });
        }
    }
}

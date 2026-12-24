// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Infrastructure.Coordination;
using Honua.Core.Features.Licensing.Abstractions;

namespace Honua.ControlPlane;

internal sealed class JobWorkerOptions
{
    public const string SectionName = "ControlPlane:JobWorker";

    // Jobs one task runs at once. Above one, a slot is kept for Layer publishes and exports.
    public int MaxConcurrentJobs { get; set; } = 3;
}

internal sealed class JobWorkerOptionsValidator : OptionsValidator<JobWorkerOptions>
{
    protected override void ValidateOptions(JobWorkerOptions options, List<string> failures)
    {
        if (options.MaxConcurrentJobs <= 0)
        {
            failures.Add($"{JobWorkerOptions.SectionName}:MaxConcurrentJobs must be greater than 0.");
        }
    }
}

internal sealed record JobExecutionStorage(
    IJobQueue JobQueue,
    IExecutionJobStore JobStore,
    IExecutionLogStore? LogStore = null);

internal sealed record JobExecutionCallbacks(
    IEnumerable<IJobExecutor> Executors,
    IEnumerable<IJobTerminalCallback> TerminalCallbacks,
    ILicenseOperationPolicy? LicensePolicy = null);

internal sealed record JobExecutionCoordination(
    ExecutionJobCancellationTokens CancellationTokens,
    PollWakeSignal<IJobQueue>? Wake = null,
    IOptions<JobWorkerOptions>? WorkerOptions = null);

internal sealed record JobExecutionRuntime(
    JobExecutionCoordination Coordination,
    ILogger<JobExecutionService> Logger,
    ITaskDeploymentProbe? DeploymentProbe = null);

internal sealed record JobReconciliationContext(
    IJobStoreClock? StoreClock = null,
    IReconcilableJobSource? ReconcilableJobs = null,
    IEnumerable<IBatchComputeBackend>? Backends = null);

internal static class JobWorkerOptionsServiceCollectionExtensions
{
    internal static IServiceCollection AddJobWorkerOptions(this IServiceCollection services)
    {
        services.AddOptions<JobWorkerOptions>()
            .BindConfiguration(JobWorkerOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<JobWorkerOptions>, JobWorkerOptionsValidator>());
        services.AddJobExecutionDependencies();
        return services;
    }

    internal static IServiceCollection AddJobExecutionDependencies(this IServiceCollection services)
    {
        services.TryAddTransient<JobExecutionStorage>();
        services.TryAddTransient<JobExecutionCallbacks>();
        services.TryAddTransient<JobExecutionCoordination>();
        services.TryAddTransient<JobExecutionRuntime>();
        services.TryAddTransient(static sp => new JobReconciliationContext(
            sp.GetService<IJobStoreClock>(),
            sp.GetService<IReconcilableJobSource>(),
            sp.GetServices<IBatchComputeBackend>()));
        return services;
    }
}

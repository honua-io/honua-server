// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;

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

internal static class JobWorkerOptionsServiceCollectionExtensions
{
    internal static IServiceCollection AddJobWorkerOptions(this IServiceCollection services)
    {
        services.AddOptions<JobWorkerOptions>()
            .BindConfiguration(JobWorkerOptions.SectionName)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<JobWorkerOptions>, JobWorkerOptionsValidator>());
        return services;
    }
}

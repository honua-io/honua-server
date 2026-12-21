// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp;
using Honua.Core.Features.ControlPlane.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Operations.Status;

internal static class OperateStatusServiceCollectionExtensions
{
    public static IServiceCollection AddOperateStatus(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<OperateSloOptions>()
            .Bind(configuration.GetSection(OperateSloOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<OperateSloOptions>, OperateSloOptionsValidator>();

        services.AddScoped(static sp => new OperateOptionalSources(
            sp.GetService<IWorkflowOperationStore>(),
            sp.GetService<McpAgentUsageTracker>()));
        services.AddScoped<OperateStatusService>();

        return services;
    }
}

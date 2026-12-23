// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.ControlPlane;
using Honua.Core.Features.Observability.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Features.Admin.LayerUsage;

internal static class LayerUsageServiceCollectionExtensions
{
    public static IServiceCollection AddHonuaLayerUsage(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        RequireRoomForHistory(configuration);
        services.AddOptions<LayerUsageOptions>()
            .Bind(configuration.GetSection(LayerUsageOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ILayerUsageStore, InMemoryLayerUsageStore>();
        services.AddScoped<LayerUsageHistory>();
        services.AddSingleton<LayerUsageAuditSinkExporter>();
        services.AddSingleton<LayerUsageBatchWriter>();
        services.AddSingleton<LayerUsageRecorder>();

        if (ControlPlaneLambdaConnectionRelease.HostsDatabasePollingLoops(configuration))
        {
            // Hosted services stop in reverse order: the recorder's last batch still finds the exporter running.
            services.AddHostedService(static provider => provider.GetRequiredService<LayerUsageAuditSinkExporter>());
            services.AddHostedService(static provider => provider.GetRequiredService<LayerUsageRecorder>());
            services.AddHostedService<LayerUsageRetentionService>();
        }
        else
        {
            // This host would never write what it sampled.
            services.PostConfigure<LayerUsageOptions>(static options => options.Enabled = false);
        }

        return services;
    }

    // Checked once here and not by the options, which would fail every request after a bad edit of a live settings file.
    private static void RequireRoomForHistory(IConfiguration configuration)
    {
        const string key = $"{LayerUsageOptions.SectionName}:{nameof(LayerUsageOptions.MaxStoredRows)}";
        if (configuration[key] is { } configured
            && !(int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) && rows >= 1))
        {
            throw new InvalidOperationException($"{key} must be a whole number of at least 1.");
        }
    }

    public static IApplicationBuilder UseHonuaLayerUsageSampling(this IApplicationBuilder app)
        => app.UseMiddleware<LayerUsageSamplingMiddleware>();
}

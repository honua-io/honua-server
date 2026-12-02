// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.ControlPlane;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Reporting.Abstractions;
using Honua.Core.Features.Reporting;
using Honua.Infrastructure.Security.Admission;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Features.Reporting;

internal static class ReportingServiceCollectionExtensions
{
    private static readonly PinnedDnsFailureMessages NarrativePinnedFailures = new(
        "Reporting narrative provider host resolves to a private, loopback, or unresolvable network address, which is not allowed.",
        "Unable to establish a connection to the reporting narrative provider host.");

    public static IServiceCollection AddAnalysisReporting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddAiExecutionAdmission(configuration);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(ReportingConfiguration.SectionName);
        if (!IsReportingEnabled(section))
        {
            return services;
        }

        services.AddReportStore(configuration);
        services.AddMemoryCache();

        services.TryAddSingleton<IAnalysisReportService, AnalysisReportService>();

        var narrativeEnabled = section.GetValue("Narrative:Enabled", defaultValue: false);
        if (narrativeEnabled)
        {
            var pinOutboundDns = section.GetValue("Narrative:PinOutboundDns", defaultValue: false);
            services.AddResilientHttpClient(
                "reporting-narrative",
                "reporting-narrative",
                HttpResiliencePolicies.FastApiDefaults with { MaxRetryAttempts = 0 },
                configureHandler: () => pinOutboundDns
                    ? CreatePinnedNarrativeHandler()
                    : PinnedDnsConnector.CreateDirectHandler());
            services.TryAddSingleton<INarrativeProvider, OpenAiNarrativeProvider>();
        }

        return services;
    }

    public static IEndpointRouteBuilder MapAnalysisReporting(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var configuration = endpoints.ServiceProvider.GetRequiredService<IConfiguration>();
        var section = configuration.GetSection(ReportingConfiguration.SectionName);
        if (!IsReportingEnabled(section))
        {
            return endpoints;
        }

        endpoints.MapAnalysisReportEndpoints();
        return endpoints;
    }

    private static void AddReportStore(this IServiceCollection services, IConfiguration configuration)
        => services.AddAnalysisReportingCore(configuration, sp =>
            sp.GetService<NpgsqlDataSource>() is not null
                ? new PostgresAnalysisReportStore(sp.GetRequiredService<JobStoreDatabase>(),
                    sp.GetRequiredService<IOptions<ReportingConfiguration>>())
                : null);

    private static bool IsReportingEnabled(IConfigurationSection section)
        => section.GetValue("Enabled", defaultValue: true);

    private static SocketsHttpHandler CreatePinnedNarrativeHandler()
        => new PinnedDnsConnector(
                static (host, cancellationToken) => Dns.GetHostAddressesAsync(host, cancellationToken),
                NarrativePinnedFailures)
            .CreateHandler(maxConnectionsPerServer: int.MaxValue);
}

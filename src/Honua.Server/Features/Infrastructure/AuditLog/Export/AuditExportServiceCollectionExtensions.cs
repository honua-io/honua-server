// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.ObjectStorage;
using Honua.Db.Postgres.Features.AuditLog;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Features.Infrastructure.AuditLog.Export;

internal static class AuditExportServiceCollectionExtensions
{
    private const string SplunkClient = "honua-audit-splunk";
    private const string SentinelClient = "honua-audit-sentinel";
    private const string S3Client = "honua-audit-s3";

    public static IServiceCollection AddHonuaAuditExport(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var section = configuration.GetSection(AuditExportOptions.SectionName);
        services.Configure<AuditExportOptions>(section);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IObjectStorageServerFolders, AuditExportServerFolders>());

        var options = new AuditExportOptions();
        section.Bind(options);

        // Shared, inert-without-sinks infrastructure.
        var deadLetterMaxBatches = section.GetValue("DeadLetterMaxBatches", InMemoryAuditDeadLetterStore.DefaultMaxBatches);
        var deadLetterMaxEvents = section.GetValue("DeadLetterMaxEvents", InMemoryAuditDeadLetterStore.DefaultMaxEvents);
        services.TryAddSingleton(_ => new InMemoryAuditDeadLetterStore(deadLetterMaxBatches, deadLetterMaxEvents));
        services.TryAddSingleton(_ => new AuditResidencyGuard(options.AllowedRegions));
        services.TryAddSingleton(sp => new AuditExportDispatcher(
            options.Dispatch,
            sp.GetRequiredService<InMemoryAuditDeadLetterStore>(),
            sp.GetRequiredService<ILogger<AuditExportDispatcher>>(),
            sp.GetRequiredService<AuditResidencyGuard>()));

        // Retention is independent of the SIEM push sinks: a bounded retention
        // window (RetentionDays > 0) schedules a background sweep that prunes
        // expired audit records even when no export sink is enabled. A
        // Postgres-backed pruner is used when a database is wired; otherwise the
        // no-op pruner keeps the sweep inert (tests / non-database hosts).
        if (options.ToRetentionPolicy().IsBounded)
        {
            var pruneBatchSize = options.RetentionPruneBatchSize;
            services.TryAddScoped<IAuditRetentionPruner>(sp =>
            {
                var connectionProvider = sp.GetService<IAdoNetDatabaseConnectionProvider>();
                if (connectionProvider is null)
                {
                    return NullAuditRetentionPruner.Instance;
                }

                return new PostgresAuditLogRetentionPruner(
                    connectionProvider,
                    sp.GetRequiredService<ILogger<PostgresAuditLogRetentionPruner>>(),
                    CreateChainRecorder(sp),
                    new AuditLogPruneOptions(BatchSize: pruneBatchSize));
            });

            services.AddHostedService<AuditRetentionPruneService>();
        }

        if (!options.Enabled)
        {
            return services;
        }

        // Sinks resolve a fresh named HttpClient from IHttpClientFactory per send rather than
        // capturing one at singleton construction (PA-081): calling CreateClient() once and
        // holding the result forever bypasses the factory's primary-handler rotation, so a
        // DNS change or broken pooled connection would wedge the sink for the process
        // lifetime. Passing the factory + name keeps each sink long-lived while every send
        // gets an up-to-date client.
        if (options.Splunk.Enabled)
        {
            services.AddHttpClient(SplunkClient)
                .ConfigurePrimaryHttpMessageHandler(CreateAuditExportHttpHandler);
            services.AddSingleton<IAuditSink>(sp => new SplunkHecAuditSink(
                sp.GetRequiredService<IHttpClientFactory>(),
                SplunkClient,
                options.Splunk));
        }

        if (options.Sentinel.Enabled)
        {
            services.AddHttpClient(SentinelClient)
                .ConfigurePrimaryHttpMessageHandler(CreateAuditExportHttpHandler);
            services.AddSingleton<IAuditSink>(sp => new SentinelAuditSink(
                sp.GetRequiredService<IHttpClientFactory>(),
                SentinelClient,
                options.Sentinel));
        }

        if (options.S3.Enabled)
        {
            services.AddHttpClient(S3Client)
                .ConfigurePrimaryHttpMessageHandler(CreateAuditExportHttpHandler);
            services.AddSingleton<IAuditSink>(sp => new S3AuditSink(
                sp.GetRequiredService<IHttpClientFactory>(),
                S3Client,
                options.S3));
        }

        if (options.Syslog.Enabled)
        {
            services.AddSingleton<IAuditSink>(_ => new SyslogAuditSink(options.Syslog));
        }

        if (options.Splunk.Enabled || options.Sentinel.Enabled || options.S3.Enabled || options.Syslog.Enabled)
        {
            services.TryAddSingleton<AuditExportBackgroundService>();
            services.AddHostedService(static sp => sp.GetRequiredService<AuditExportBackgroundService>());
        }

        return services;
    }

    private static AuditRetentionChainRecorder CreateChainRecorder(IServiceProvider sp)
    {
        var auditLog = sp.GetRequiredService<IAuditLog>();
        var verifier = sp.GetRequiredService<IAuditLogIntegrityVerifier>();
        return AuditChainKeyMaterial.IsConfigured(sp.GetService<AuditChainKeySnapshot>()?.Key ?? default)
            ? AuditRetentionChainRecorder.ForKeyedChain(auditLog, verifier)
            : AuditRetentionChainRecorder.ForUnkeyedChain(auditLog, verifier);
    }

    // Redirects are disabled so 3xx responses cannot replay Authorization headers or audit payloads to another host.
    private static SocketsHttpHandler CreateAuditExportHttpHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };
}

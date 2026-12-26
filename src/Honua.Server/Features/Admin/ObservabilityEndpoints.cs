// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Monitoring;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin;

internal static class ObservabilityEndpoints
{
    private const string ExporterStateConfigured = "configured";
    private const string ExporterStateDisabled = "disabled";
    private const string ExporterStateMisconfigured = "misconfigured";
    private const string ExporterStateNotConfigured = "notConfigured";
    private const string ProbeStateUnknown = "unknown";
    private const string ProbeStateDisabled = "disabled";
    private const string ProbeStateHealthy = "healthy";
    private const string ProbeStateUnreachable = "unreachable";
    private const string ProbeStateAuthFailure = "authFailure";
    private const string ProbeStateExporterMisconfigured = "exporterMisconfigured";
    private const string ProbeStateTelemetryDisabled = "telemetryDisabled";
    private const string MigrationPlanUnavailableMessage = "Migration planning is temporarily unavailable.";

    public static void MapAdminObservabilityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v{version:apiVersion}/admin/observability")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Admin", "Observability")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        group.MapGet("/errors", HandleGetRecentErrors)
            .WithDisplayName("Get Recent Errors")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<RecentErrorsResponse>();

        group.MapGet("/telemetry", HandleGetTelemetryStatus)
            .WithDisplayName("Get Telemetry Status")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<ObservabilityStatusResponse>();

        group.MapGet("/migrations", HandleGetMigrationStatus)
            .WithDisplayName("Get Migration Status")
            .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }))
            .Produces<MigrationObservabilityResponse>();
    }

    private static async Task<IResult> HandleGetRecentErrors(
        [FromServices] RecentErrorBuffer buffer,
        HttpContext context)
    {
        var store = context.RequestServices.GetService<Honua.Core.Features.Observability.Abstractions.IRecentServerObservabilityStore>();
        var errors = await SharedRecentServerEventWriter
            .ReadRecentErrorsAsync(buffer, store, context.RequestAborted)
            .ConfigureAwait(false);
        var response = new RecentErrorsResponse
        {
            Capacity = buffer.Capacity,
            InstanceId = buffer.InstanceId,
            Errors = errors
        };

        return Results.Json(response, MetricsJsonContext.Default.RecentErrorsResponse);
    }

    private static IResult HandleGetTelemetryStatus(
        [FromServices] IOptions<TracingOptions> options,
        [FromServices] IConfiguration configuration,
        [FromServices] BackgroundOtlpProbe? probe = null)
    {
        var tracingOptions = options.Value;
        var otlpEndpoint = ResolveOtlpEndpoint(tracingOptions, configuration);
        var otlpHeaders = ResolveOtlpHeaders(tracingOptions, configuration);
        var otlpConfigured = !string.IsNullOrWhiteSpace(otlpEndpoint);
        var otlpEndpointValid = IsValidOtlpEndpoint(otlpEndpoint);
        var telemetryPipelineConfigured = IsTelemetryPipelineConfigured(configuration);
        var otlpExporterState = telemetryPipelineConfigured
            ? ResolveOtlpExporterState(otlpConfigured, otlpEndpointValid)
            : ExporterStateDisabled;
        var probeSnapshot = probe?.Snapshot;
        var probeState = ResolveProbeState(probeSnapshot, telemetryPipelineConfigured, otlpExporterState);

        var response = new ObservabilityStatusResponse
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Realtime = new ObservabilityRealtimeStatus
            {
                Supported = true,
                StreamPath = AdminRealtimeContract.LivePath,
                Protocol = AdminRealtimeContract.Protocol,
                Events = [AdminRealtimeContract.StatusChangedEventName]
            },
            TracingEnabled = tracingOptions.Enabled,
            MetricsEnabled = telemetryPipelineConfigured,
            LogsEnabled = telemetryPipelineConfigured,
            OtlpConfigured = otlpConfigured,
            OtlpEndpointValid = otlpEndpointValid,
            OtlpEndpoint = otlpConfigured ? RedactOtlpEndpoint(otlpEndpoint) : null,
            OtlpHeadersConfigured = !string.IsNullOrWhiteSpace(otlpHeaders),
            OtlpExporterState = otlpExporterState,
            TraceExportState = tracingOptions.Enabled ? otlpExporterState : ExporterStateDisabled,
            MetricsExportState = telemetryPipelineConfigured ? otlpExporterState : ExporterStateDisabled,
            LogExportState = telemetryPipelineConfigured ? otlpExporterState : ExporterStateDisabled,
            OtlpProbeState = probeState,
            OtlpLastProbeError = probeSnapshot?.LastError,
            OtlpLastProbedAt = probeSnapshot?.ProbedAt
        };

        return Results.Json(response, MetricsJsonContext.Default.ObservabilityStatusResponse);
    }

    private static string ResolveProbeState(
        OtlpProbeSnapshot? snapshot,
        bool telemetryPipelineConfigured,
        string otlpExporterState)
    {
        if (!telemetryPipelineConfigured)
        {
            return ProbeStateTelemetryDisabled;
        }

        if (otlpExporterState == ExporterStateMisconfigured)
        {
            return ProbeStateExporterMisconfigured;
        }

        if (snapshot is null)
        {
            return ProbeStateUnknown;
        }

        return snapshot.State switch
        {
            OtlpProbeState.Disabled => ProbeStateDisabled,
            OtlpProbeState.Healthy => ProbeStateHealthy,
            OtlpProbeState.Unreachable => ProbeStateUnreachable,
            OtlpProbeState.AuthFailure => ProbeStateAuthFailure,
            _ => ProbeStateUnknown
        };
    }

    private static async Task<IResult> HandleGetMigrationStatus(
        [FromServices] IConfiguration configuration,
        [FromServices] IDatabaseMigrationRunner migrationRunner,
        [FromServices] MigrationState migrationState,
        [FromServices] IOptions<MigrationSafetyOptions> migrationSafetyOptions,
        [FromServices] MigrationBackupHookState backupHookState,
        HttpContext context)
    {
        var response = new MigrationObservabilityResponse
        {
            Status = DeployPreflightProbe.GetMigrationStatusLabel(migrationState.Status),
            IsReady = migrationState.IsReady,
            IsFailed = migrationState.IsFailed,
            Message = DeployPreflightProbe.GetMigrationStatusMessage(migrationState),
            GeneratedAt = DateTimeOffset.UtcNow
        };

        var secretResolver = context.RequestServices.GetService<IConnectionSecretResolver>();
        var connectionString = await ConnectionStringResolutionHelper.ResolveDefaultConnectionStringAsync(
            configuration,
            secretResolver,
            context.RequestAborted).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return Results.Json(
                response with
                {
                    PlanAvailable = false,
                    PlanError = "No database connection string configured."
                },
                MetricsJsonContext.Default.MigrationObservabilityResponse);
        }

        var plan = await migrationRunner.PlanMigrationsAsync(
            connectionString,
            typeof(Program).Assembly,
            context.RequestAborted).ConfigureAwait(false);

        return Results.Json(
            response with
            {
                PlanAvailable = plan.Successful,
                UpgradeRequired = plan.UpgradeRequired,
                PendingScripts = plan.PendingScripts,
                ScriptBindings = plan.ScriptBindings,
                ContractApprovalNonce = plan.ContractApprovalNonce,
                ExecutedButNotDiscoveredScripts = plan.ExecutedButNotDiscoveredScripts,
                PlanError = plan.Successful ? null : MigrationPlanUnavailableMessage,
                BackupHook = plan.Successful
                    ? MigrationBackupHookStatusMapper.Build(
                        plan,
                        migrationSafetyOptions.Value,
                        backupHookState.Latest)
                    : null
            },
            MetricsJsonContext.Default.MigrationObservabilityResponse);
    }

    private static string? ResolveOtlpEndpoint(TracingOptions tracingOptions, IConfiguration configuration)
    {
        if (!string.IsNullOrWhiteSpace(tracingOptions.OtlpEndpoint))
        {
            return tracingOptions.OtlpEndpoint;
        }

        return configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
    }

    private static string? ResolveOtlpHeaders(TracingOptions tracingOptions, IConfiguration configuration)
    {
        if (!string.IsNullOrWhiteSpace(tracingOptions.OtlpHeaders))
        {
            return tracingOptions.OtlpHeaders;
        }

        return configuration["OTEL_EXPORTER_OTLP_HEADERS"];
    }

    private static bool IsTelemetryPipelineConfigured(IConfiguration configuration)
    {
        var tracingSection = configuration.GetSection(TracingOptions.SectionName);
        return tracingSection.Exists() || tracingSection.GetValue<bool>(nameof(TracingOptions.Enabled));
    }

    // Strips userinfo, query strings, and fragments from absolute OTLP endpoint URIs.
    private static string? RedactOtlpEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            return endpoint;
        }

        if (string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment))
        {
            return endpoint;
        }

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };
        return uri.AbsolutePath == "/" && !endpoint.Contains("://", StringComparison.Ordinal)
            ? builder.Uri.AbsoluteUri
            : builder.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }

    private static bool IsValidOtlpEndpoint(string? otlpEndpoint)
        => !string.IsNullOrWhiteSpace(otlpEndpoint) &&
           Uri.TryCreate(otlpEndpoint, UriKind.Absolute, out var uri) &&
           (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string ResolveOtlpExporterState(bool otlpConfigured, bool otlpEndpointValid)
    {
        if (!otlpConfigured)
        {
            return ExporterStateNotConfigured;
        }

        return otlpEndpointValid ? ExporterStateConfigured : ExporterStateMisconfigured;
    }
}
